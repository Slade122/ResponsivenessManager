using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace ResponsivenessManager.Core.Updates;

public sealed record ReleaseUpdate(Version Version, Uri DownloadUrl, string Sha256, long Size);

/// <summary>Only release metadata is fetched by CheckAsync. Downloading requires a separate caller action.</summary>
public sealed partial class GitHubReleaseClient(HttpClient http)
{
    public const string AssetName = "ResponsivenessManager-win-x64.zip";
    public const string Repository = "Slade122/ResponsivenessManager";
    internal const long MaximumDownloadBytes = 2L * 1024 * 1024 * 1024;

    [GeneratedRegex(@"\Av(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)\z", RegexOptions.CultureInvariant)]
    private static partial Regex StableTag();

    public static Version? ParseStableTag(string? tag) =>
        tag is not null && StableTag().IsMatch(tag) && Version.TryParse(tag[1..], out var version) ? version : null;

    public async Task<ReleaseUpdate?> CheckAsync(Version current, CancellationToken cancellationToken)
    {
        try { return await CheckReleaseMetadataAsync(current, cancellationToken); }
        catch (Exception exception) when (exception is JsonException or KeyNotFoundException or
            InvalidOperationException or FormatException or OverflowException or ArgumentException)
        {
            throw new InvalidDataException("GitHub returned invalid release metadata. No update can be installed.", exception);
        }
    }

    private async Task<ReleaseUpdate?> CheckReleaseMetadataAsync(Version current, CancellationToken cancellationToken)
    {
        Version? newestVersion = null;
        JsonElement newestRelease = default;
        // Do not assume "latest" is the highest stable version (GitHub permits marking older releases latest).
        for (var page = 1; page <= 10; page++)
        {
            using var request = Request(new Uri($"https://api.github.com/repos/{Repository}/releases?per_page=100&page={page}"));
            using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
            EnsureHttps(response.RequestMessage?.RequestUri);
            if (response.StatusCode == HttpStatusCode.NotFound)
                throw new HttpRequestException("The GitHub releases endpoint was not found. The update status could not be determined.");
            if (response.StatusCode is HttpStatusCode.Forbidden or HttpStatusCode.TooManyRequests)
                throw new HttpRequestException("GitHub refused the update check (possibly its API rate limit). Try again later.");
            response.EnsureSuccessStatusCode();
            await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
            using var document = await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken);
            var releases = document.RootElement;
            foreach (var release in releases.EnumerateArray())
            {
                if (release.GetProperty("draft").GetBoolean() || release.GetProperty("prerelease").GetBoolean()) continue;
                var version = ParseStableTag(release.GetProperty("tag_name").GetString());
                if (version is null || version <= new Version(current.Major, current.Minor, Math.Max(0, current.Build)) ||
                    newestVersion is not null && version <= newestVersion) continue;
                newestVersion = version;
                newestRelease = release.Clone();
            }
            if (releases.GetArrayLength() < 100) break;
            if (page == 10) throw new InvalidDataException("Too many release pages to determine the newest stable release safely.");
        }
        if (newestVersion is null) return null;
        // Validate the highest stable release only: missing/incomplete assets must never select an older release.
        foreach (var asset in newestRelease.GetProperty("assets").EnumerateArray())
        {
            if (asset.GetProperty("name").GetString() != AssetName) continue;
            if (!asset.TryGetProperty("state", out var state) || state.GetString() != "uploaded")
                throw new InvalidDataException("The newest release asset has not finished uploading. Try again later.");
            var url = new Uri(asset.GetProperty("browser_download_url").GetString()!);
            EnsureHttps(url);
            if (!url.Host.Equals("github.com", StringComparison.OrdinalIgnoreCase) ||
                !url.IsDefaultPort ||
                url.AbsolutePath != $"/{Repository}/releases/download/v{newestVersion}/{AssetName}")
                throw new InvalidDataException("The update asset URL does not belong to the expected GitHub repository.");
            var digest = asset.TryGetProperty("digest", out var value) ? value.GetString() : null;
            var update = new ReleaseUpdate(newestVersion, url, digest ?? "", asset.GetProperty("size").GetInt64());
            Validate(update);
            return update;
        }
        throw new InvalidDataException($"The newest stable release does not contain {AssetName}. Automatic installation is disabled.");
    }

    internal static void Validate(ReleaseUpdate update)
    {
        EnsureHttps(update.DownloadUrl);
        if (ParseStableTag("v" + update.Version) is null ||
            !update.DownloadUrl.Host.Equals("github.com", StringComparison.OrdinalIgnoreCase) ||
            !update.DownloadUrl.IsDefaultPort || update.DownloadUrl.Query.Length != 0 || update.DownloadUrl.Fragment.Length != 0 ||
            update.DownloadUrl.AbsolutePath != $"/{Repository}/releases/download/v{update.Version}/{AssetName}")
            throw new InvalidDataException("The update URL must identify the exact GitHub repository, stable tag, and x64 asset.");
        if (!update.Sha256.StartsWith("sha256:", StringComparison.Ordinal) ||
            update.Sha256.Length != 71 || !update.Sha256[7..].All(Uri.IsHexDigit))
            throw new InvalidDataException("The newest release has no valid GitHub SHA-256 digest. Automatic installation is disabled.");
        if (update.Size <= 0 || update.Size > MaximumDownloadBytes)
            throw new InvalidDataException("The release asset is missing or has an unsupported size.");
    }

    public async Task DownloadAsync(ReleaseUpdate update, string destination, CancellationToken cancellationToken)
    {
        Validate(update);
        var created = false;
        try
        {
            using var request = Request(update.DownloadUrl);
            using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
            EnsureHttps(response.RequestMessage?.RequestUri);
            response.EnsureSuccessStatusCode();
            if (response.Content.Headers.ContentLength is long length && length != update.Size)
                throw new InvalidDataException("The update download size differs from GitHub release metadata.");
            await using var input = await response.Content.ReadAsStreamAsync(cancellationToken);
            await using var output = new FileStream(destination, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, true);
            created = true;
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            var buffer = new byte[81920];
            long total = 0;
            int count;
            while ((count = await input.ReadAsync(buffer, cancellationToken)) > 0)
            {
                total += count;
                if (total > update.Size) throw new InvalidDataException("The update exceeds its advertised size.");
                hash.AppendData(buffer, 0, count);
                await output.WriteAsync(buffer.AsMemory(0, count), cancellationToken);
            }
            if (total != update.Size || !CryptographicOperations.FixedTimeEquals(hash.GetHashAndReset(), Convert.FromHexString(update.Sha256[7..])))
                throw new InvalidDataException("The update failed SHA-256 verification. Nothing has been installed.");
        }
        catch
        {
            // Only delete a file created by this operation; callers use a fresh, private staging directory.
            if (created && File.Exists(destination)) File.Delete(destination);
            throw;
        }
    }

    private static HttpRequestMessage Request(Uri uri)
    {
        EnsureHttps(uri);
        var request = new HttpRequestMessage(HttpMethod.Get, uri);
        request.Headers.UserAgent.ParseAdd("ResponsivenessManager-Updater/1.0");
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));
        request.Headers.Add("X-GitHub-Api-Version", "2022-11-28");
        return request;
    }

    internal static void EnsureHttps(Uri? uri)
    {
        if (uri is null || !uri.IsAbsoluteUri || uri.Scheme != Uri.UriSchemeHttps || !string.IsNullOrEmpty(uri.UserInfo))
            throw new InvalidDataException("Updates require an authenticated HTTPS connection.");
    }

    /// <summary>Validate every redirect before following it; never send even one request over HTTP.</summary>
    public static HttpClient CreateHttpClient() => new(new HttpsRedirectHandler())
    {
        Timeout = TimeSpan.FromMinutes(15)
    };

    internal sealed class HttpsRedirectHandler : DelegatingHandler
    {
        public HttpsRedirectHandler(HttpMessageHandler? transport = null) : base(transport ?? new HttpClientHandler { AllowAutoRedirect = false }) { }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var uri = request.RequestUri!;
            for (var redirects = 0; ; redirects++)
            {
                EnsureHttps(uri);
                using var next = Request(uri);
                var response = await base.SendAsync(next, cancellationToken);
                if ((int)response.StatusCode is not (301 or 302 or 303 or 307 or 308)) return response;
                var location = response.Headers.Location;
                response.Dispose();
                if (redirects >= 5 || location is null) throw new HttpRequestException("Invalid or excessive GitHub download redirects.");
                uri = location.IsAbsoluteUri ? location : new Uri(uri, location);
            }
        }
    }
}
