using System.Diagnostics;
using System.IO.Compression;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using ResponsivenessManager.Core.Updates;

namespace ResponsivenessManager.Tests;

public sealed class UpdateTests : IDisposable
{
    // Every write, extraction, and installer invocation is confined to this fresh temporary fixture.
    private readonly string root = Path.Combine(Path.GetTempPath(), "ResponsivenessManager-update-tests", Guid.NewGuid().ToString("N"));
    private static readonly byte[] Payload = Encoding.UTF8.GetBytes("test release bytes");
    private static string Digest => "sha256:" + Convert.ToHexString(SHA256.HashData(Payload)).ToLowerInvariant();
    private static readonly Uri DownloadUri = new("https://github.com/Slade122/ResponsivenessManager/releases/download/v2.0.0/ResponsivenessManager-win-x64.zip");
    private readonly List<IDisposable> guards = [];
    private readonly List<string> protectedFixtures = [];
    // Two independently cold Windows PowerShell/C# startups precede installer readiness.
    private static readonly TimeSpan HelperProcessBudget = TimeSpan.FromSeconds(UpdateInstaller.InstallerReadyTimeoutSeconds + 45);
    private string? resultPath;

    public UpdateTests() => Directory.CreateDirectory(root);
    public void Dispose()
    {
        foreach (var guard in guards.AsEnumerable().Reverse()) guard.Dispose();
        foreach (var fixture in protectedFixtures)
        {
            var deadline = DateTime.UtcNow.AddSeconds(5);
            while (true)
            {
                try { Directory.Delete(fixture, true); break; }
                catch (IOException) when (DateTime.UtcNow < deadline) { Thread.Sleep(50); }
            }
        }
        Directory.Delete(root, true);
    }

    private string PathInFixture(string name) => Path.Combine(root, name);

    [Theory]
    [InlineData("v1.2.3", true)]
    [InlineData("v0.0.0", true)]
    [InlineData("v1.2.3-beta", false)]
    [InlineData("1.2.3", false)]
    [InlineData("v01.2.3", false)]
    [InlineData("v1.2.3.4", false)]
    [InlineData("v9999999999999.2.3", false)]
    [InlineData("v1.2.3\n", false)]
    public void OnlyExactStableTagsAreAccepted(string tag, bool valid) =>
        Assert.Equal(valid, GitHubReleaseClient.ParseStableTag(tag) is not null);

    private static object Release(string tag = "v2.0.0", bool prerelease = false, bool draft = false,
        string? digest = "default", string? state = "uploaded", bool asset = true) => new
        {
            tag_name = tag, prerelease, draft,
            assets = asset ? new[] { new { name = GitHubReleaseClient.AssetName, state,
                digest = digest == "default" ? Digest : digest, size = Payload.Length, browser_download_url = DownloadUri.ToString() } } : []
        };

    private sealed class StubHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var response = await send(request, cancellationToken);
            response.RequestMessage = request;
            return response;
        }
    }

    private static HttpClient Metadata(params object[] releases) => new(new StubHandler((request, _) =>
    {
        Assert.Equal("https", request.RequestUri!.Scheme);
        Assert.Contains("ResponsivenessManager-Updater", request.Headers.UserAgent.ToString());
        return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(JsonSerializer.Serialize(releases)) });
    }));

    [Fact]
    public async Task HighestStableReleaseWinsWithoutDownloading()
    {
        using var http = Metadata(Release("v1.9.9"), Release("v3.0.0", prerelease: true),
            Release("v4.0.0", draft: true), Release("v2.0.0"), Release("v9.0.0-preview"));
        var update = await new GitHubReleaseClient(http).CheckAsync(new Version(1, 0, 0, 123), default);
        Assert.Equal(new Version(2, 0, 0), update!.Version);
        Assert.Equal(Digest, update.Sha256);
    }

    [Theory]
    [InlineData(null, "uploaded")]
    [InlineData("", "uploaded")]
    [InlineData("sha256:abcd", "uploaded")]
    [InlineData("sha512:abcd", "uploaded")]
    [InlineData("default", "new")]
    [InlineData("default", "starter")]
    [InlineData("default", null)]
    public async Task IncompleteNewestAssetFailsClosedWithoutOlderFallback(string? digest, string? state)
    {
        using var http = Metadata(Release("v1.5.0"), Release(digest: digest, state: state));
        await Assert.ThrowsAsync<InvalidDataException>(() => new GitHubReleaseClient(http).CheckAsync(new Version(1, 0, 0), default));
    }

    [Fact]
    public async Task MissingNewestAssetFailsClosed()
    {
        using var http = Metadata(Release("v1.5.0"), Release(asset: false));
        var exception = await Assert.ThrowsAsync<InvalidDataException>(() => new GitHubReleaseClient(http).CheckAsync(new Version(1, 0, 0), default));
        Assert.Contains(GitHubReleaseClient.AssetName, exception.Message);
    }

    [Fact]
    public async Task EqualAndOlderVersionsMeanNoUpdate()
    {
        using var http = Metadata(Release(), Release("v1.0.0"));
        Assert.Null(await new GitHubReleaseClient(http).CheckAsync(new Version(2, 0, 0, 9), default));
    }

    [Fact]
    public async Task EmptyRepositoryMeansNoUpdate()
    {
        using var http = Metadata();
        Assert.Null(await new GitHubReleaseClient(http).CheckAsync(new Version(1, 0, 0), default));
    }

    [Theory]
    [InlineData(HttpStatusCode.Forbidden)]
    [InlineData(HttpStatusCode.TooManyRequests)]
    [InlineData(HttpStatusCode.InternalServerError)]
    [InlineData(HttpStatusCode.NotFound)]
    public async Task ApiErrorsAreNotReportedAsNoUpdate(HttpStatusCode status)
    {
        using var http = new HttpClient(new StubHandler((_, _) => Task.FromResult(new HttpResponseMessage(status))));
        await Assert.ThrowsAsync<HttpRequestException>(() => new GitHubReleaseClient(http).CheckAsync(new Version(1, 0, 0), default));
    }

    [Fact]
    public async Task MalformedMetadataProducesMeaningfulFailure()
    {
        using var http = Metadata(new { tag_name = "v2.0.0" });
        var exception = await Assert.ThrowsAsync<InvalidDataException>(() =>
            new GitHubReleaseClient(http).CheckAsync(new Version(1, 0, 0), default));
        Assert.Contains("invalid release metadata", exception.Message);
    }

    [Fact]
    public async Task MetadataPaginationFindsHigherVersionOnNextPage()
    {
        var calls = 0;
        using var http = new HttpClient(new StubHandler((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(JsonSerializer.Serialize(++calls == 1
                ? Enumerable.Range(0, 100).Select(_ => Release("v1.1.0")).ToArray() : [Release("v2.0.0")]))
        })));
        Assert.Equal(new Version(2, 0, 0), (await new GitHubReleaseClient(http).CheckAsync(new Version(1, 0, 0), default))!.Version);
        Assert.Equal(2, calls);
    }

    [Fact]
    public async Task DownloadVerifiesDigestAndPreservesExistingFiles()
    {
        using var http = new HttpClient(new StubHandler((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            { Content = new ByteArrayContent(Payload) })));
        var client = new GitHubReleaseClient(http);
        var update = new ReleaseUpdate(new Version(2, 0, 0), DownloadUri, Digest, Payload.Length);
        var path = PathInFixture("release.zip");
        await client.DownloadAsync(update, path, default);
        Assert.Equal(Payload, File.ReadAllBytes(path));
        await Assert.ThrowsAsync<IOException>(() => client.DownloadAsync(update, path, default));
        Assert.Equal(Payload, File.ReadAllBytes(path));
    }

    [Theory]
    [InlineData("https://example.com/Slade122/ResponsivenessManager/releases/download/v2.0.0/ResponsivenessManager-win-x64.zip")]
    [InlineData("https://github.com/attacker/ResponsivenessManager/releases/download/v2.0.0/ResponsivenessManager-win-x64.zip")]
    [InlineData("https://github.com/Slade122/Other/releases/download/v2.0.0/ResponsivenessManager-win-x64.zip")]
    [InlineData("https://github.com/Slade122/ResponsivenessManager/releases/download/v1.0.0/ResponsivenessManager-win-x64.zip")]
    [InlineData("https://github.com/Slade122/ResponsivenessManager/releases/download/v2.0.0/Other.zip")]
    [InlineData("https://github.com:8443/Slade122/ResponsivenessManager/releases/download/v2.0.0/ResponsivenessManager-win-x64.zip")]
    [InlineData("https://github.com/Slade122/ResponsivenessManager/releases/download/v2.0.0/ResponsivenessManager-win-x64.zip?other=true")]
    public async Task PublicDownloadEntryPointIndependentlyValidatesExactReleaseUrl(string url)
    {
        var calls = 0;
        using var http = new HttpClient(new StubHandler((_, _) =>
        {
            calls++;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK));
        }));
        await Assert.ThrowsAsync<InvalidDataException>(() => new GitHubReleaseClient(http).DownloadAsync(
            new(new Version(2, 0, 0), new Uri(url), Digest, Payload.Length), PathInFixture("release.zip"), default));
        Assert.Equal(0, calls);
        Assert.False(File.Exists(PathInFixture("release.zip")));
    }

    [Fact]
    public async Task HashMismatchDeletesPartialDownload()
    {
        using var http = new HttpClient(new StubHandler((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            { Content = new ByteArrayContent(Payload) })));
        var path = PathInFixture("release.zip");
        await Assert.ThrowsAsync<InvalidDataException>(() => new GitHubReleaseClient(http).DownloadAsync(
            new(new Version(2, 0, 0), DownloadUri, "sha256:" + new string('0', 64), Payload.Length), path, default));
        Assert.False(File.Exists(path));
    }

    [Fact]
    public async Task TruncatedDownloadFails()
    {
        using var http = new HttpClient(new StubHandler((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            { Content = new ByteArrayContent(Payload[..^1]) })));
        await Assert.ThrowsAsync<InvalidDataException>(() => new GitHubReleaseClient(http).DownloadAsync(
            new(new Version(2, 0, 0), DownloadUri, Digest, Payload.Length), PathInFixture("release.zip"), default));
        Assert.False(File.Exists(PathInFixture("release.zip")));
    }

    [Fact]
    public async Task CancelledNetworkOperationDoesNotInstallOrLeaveDownload()
    {
        using var cancellation = new CancellationTokenSource();
        using var http = new HttpClient(new StubHandler(async (_, token) =>
        {
            cancellation.Cancel();
            await Task.Delay(Timeout.Infinite, token);
            return new HttpResponseMessage(HttpStatusCode.OK);
        }));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => new GitHubReleaseClient(http).DownloadAsync(
            new(new Version(2, 0, 0), DownloadUri, Digest, Payload.Length), PathInFixture("release.zip"), cancellation.Token));
        Assert.False(File.Exists(PathInFixture("release.zip")));
    }

    private sealed class CancelMidDownloadStream(CancellationTokenSource cancellation) : MemoryStream(Payload)
    {
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (Position > 0) cancellation.Cancel();
            cancellationToken.ThrowIfCancellationRequested();
            return base.ReadAsync(buffer[..Math.Min(buffer.Length, 4)], cancellationToken);
        }
    }

    [Fact]
    public async Task CancellationAfterBytesAreWrittenRemovesPartialFile()
    {
        using var cancellation = new CancellationTokenSource();
        using var http = new HttpClient(new StubHandler((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StreamContent(new CancelMidDownloadStream(cancellation))
        })));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => new GitHubReleaseClient(http).DownloadAsync(
            new(new Version(2, 0, 0), DownloadUri, Digest, Payload.Length), PathInFixture("release.zip"), cancellation.Token));
        Assert.False(File.Exists(PathInFixture("release.zip")));
    }

    [Theory]
    [InlineData(HttpStatusCode.NotFound)]
    [InlineData(HttpStatusCode.InternalServerError)]
    public async Task DownloadHttpErrorDoesNotCreateAnArchive(HttpStatusCode status)
    {
        using var http = new HttpClient(new StubHandler((_, _) => Task.FromResult(new HttpResponseMessage(status))));
        await Assert.ThrowsAsync<HttpRequestException>(() => new GitHubReleaseClient(http).DownloadAsync(
            new(new Version(2, 0, 0), DownloadUri, Digest, Payload.Length), PathInFixture("release.zip"), default));
        Assert.False(File.Exists(PathInFixture("release.zip")));
    }

    [Theory]
    [InlineData("http://github.com/file")]
    [InlineData("https://user:password@github.com/file")]
    public void InsecureUrlsAreRefused(string url) =>
        Assert.Throws<InvalidDataException>(() => GitHubReleaseClient.EnsureHttps(new Uri(url)));

    [Fact]
    public async Task HttpsDowngradeRedirectIsRefusedBeforeSending()
    {
        var calls = 0;
        using var http = new HttpClient(new GitHubReleaseClient.HttpsRedirectHandler(new StubHandler((_, _) =>
        {
            calls++;
            var response = new HttpResponseMessage(HttpStatusCode.Redirect);
            response.Headers.Location = new Uri("http://insecure.example/download");
            return Task.FromResult(response);
        })));
        await Assert.ThrowsAsync<InvalidDataException>(() => http.GetAsync(DownloadUri));
        Assert.Equal(1, calls);
    }

    [Fact]
    public async Task HttpsAssetRedirectsAreFollowedWithABoundedCount()
    {
        var calls = 0;
        using var http = new HttpClient(new GitHubReleaseClient.HttpsRedirectHandler(new StubHandler((request, _) =>
        {
            calls++;
            Assert.Equal("https", request.RequestUri!.Scheme);
            var response = new HttpResponseMessage(HttpStatusCode.Redirect);
            response.Headers.Location = new Uri("https://release-assets.githubusercontent.com/download");
            return Task.FromResult(response);
        })));
        await Assert.ThrowsAsync<HttpRequestException>(() => http.GetAsync(DownloadUri));
        Assert.Equal(6, calls);
    }

    private string CreateArchive(params string[] extra)
    {
        var path = PathInFixture("release.zip");
        using var zip = ZipFile.Open(path, ZipArchiveMode.Create);
        foreach (var name in new[] { UpdatePackage.ExecutableName, "FrameOverlay.exe", "ResponsivenessManager.dll", "ResponsivenessManager.Core.dll",
                     "ResponsivenessManager.runtimeconfig.json", "ResponsivenessManager.deps.json", "ResponsivenessManager.pri", "Assets/AppIcon.ico",
                     "ResponsivenessManager.FanWorker.exe", "ResponsivenessManager.FanWorker.dll",
                     "ResponsivenessManager.FanWorker.runtimeconfig.json", "ResponsivenessManager.FanWorker.deps.json",
                     "ResponsivenessManager.StartupWorker.exe", "ResponsivenessManager.StartupWorker.dll",
                     "ResponsivenessManager.StartupWorker.runtimeconfig.json", "ResponsivenessManager.StartupWorker.deps.json" }.Concat(extra))
        {
            using var writer = new StreamWriter(zip.CreateEntry(name).Open());
            writer.Write("fixture content");
        }
        return path;
    }

    [Fact]
    public void RootLayoutExtractsWithoutTouchingOtherFiles()
    {
        var archive = CreateArchive("Assets/icon.ico");
        var stage = PathInFixture("stage");
        UpdatePackage.Extract(archive, stage, default);
        Assert.True(File.Exists(Path.Combine(stage, UpdatePackage.ExecutableName)));
        Assert.True(File.Exists(Path.Combine(stage, "FrameOverlay.exe")));
        Assert.True(File.Exists(Path.Combine(stage, "Assets/icon.ico")));
    }

    [Theory]
    [InlineData("../escape.txt")]
    [InlineData("Assets\\..\\escape.txt")]
    [InlineData("/escape.txt")]
    [InlineData("C:/escape.txt")]
    [InlineData("a:stream")]
    [InlineData("Assets/NUL.txt")]
    [InlineData("Assets/trailing.")]
    [InlineData("Assets/trailing ")]
    [InlineData("settings.json")]
    [InlineData("Recordings/saved.jsonl")]
    [InlineData(".git/config")]
    [InlineData("RESPONSIVENESSMANAGER.EXE")]
    public void UnsafeOrDuplicateArchiveEntriesAreRejectedAndCleaned(string entry)
    {
        var archive = CreateArchive(entry);
        var stage = PathInFixture("stage");
        Assert.Throws<InvalidDataException>(() => UpdatePackage.Extract(archive, stage, default));
        Assert.False(Directory.Exists(stage));
        Assert.False(File.Exists(PathInFixture("escape.txt")));
    }

    [Fact]
    public void SymlinkArchiveIsRejected()
    {
        var archive = CreateArchive();
        using (var zip = ZipFile.Open(archive, ZipArchiveMode.Update))
            zip.CreateEntry("link").ExternalAttributes = unchecked((int)0xA1FF0000);
        Assert.Throws<InvalidDataException>(() => UpdatePackage.Extract(archive, PathInFixture("stage"), default));
    }

    [Fact]
    public void MissingRootExecutableIsRejected()
    {
        var archive = CreateArchive();
        using (var zip = ZipFile.Open(archive, ZipArchiveMode.Update))
            zip.GetEntry(UpdatePackage.ExecutableName)!.Delete();
        Assert.Throws<InvalidDataException>(() => UpdatePackage.Extract(archive, PathInFixture("stage"), default));
    }

    [Fact]
    public void OverlayMustBeBundledAtZipRoot()
    {
        var archive = CreateArchive("tools/FrameOverlay.exe");
        using (var zip = ZipFile.Open(archive, ZipArchiveMode.Update))
            zip.GetEntry("FrameOverlay.exe")!.Delete();
        var stage = PathInFixture("stage");
        var error = Assert.Throws<InvalidDataException>(() => UpdatePackage.Extract(archive, stage, default));
        Assert.Contains("FrameOverlay.exe", error.Message);
        Assert.False(Directory.Exists(stage));
    }

    [Fact]
    public void MissingWorkerRuntimeConfigIsRejected()
    {
        var archive = CreateArchive();
        using (var zip = ZipFile.Open(archive, ZipArchiveMode.Update))
            zip.GetEntry("ResponsivenessManager.StartupWorker.runtimeconfig.json")!.Delete();
        var exception = Assert.Throws<InvalidDataException>(() => UpdatePackage.Extract(archive, PathInFixture("stage"), default));
        Assert.Contains("ResponsivenessManager.StartupWorker.runtimeconfig.json", exception.Message);
    }

    [Fact]
    public void LegacyResourcesPriCannotReplacePublishedApplicationPri()
    {
        var archive = CreateArchive();
        using (var zip = ZipFile.Open(archive, ZipArchiveMode.Update))
        {
            zip.GetEntry("ResponsivenessManager.pri")!.Delete();
            using var writer = new StreamWriter(zip.CreateEntry("resources.pri").Open());
            writer.Write("incorrect legacy filename");
        }
        var exception = Assert.Throws<InvalidDataException>(() => UpdatePackage.Extract(archive, PathInFixture("stage"), default));
        Assert.Contains("ResponsivenessManager.pri", exception.Message);
    }

    [Fact]
    public void ExtractionHonorsCancellationAndDoesNotReuseDirectories()
    {
        var archive = CreateArchive();
        var stage = PathInFixture("stage");
        Assert.ThrowsAny<OperationCanceledException>(() => UpdatePackage.Extract(archive, stage, new CancellationToken(true)));
        Assert.False(Directory.Exists(stage));
        Directory.CreateDirectory(stage);
        File.WriteAllText(Path.Combine(stage, "keep"), "user data");
        Assert.Throws<IOException>(() => UpdatePackage.Extract(archive, stage, default));
        Assert.Equal("user data", File.ReadAllText(Path.Combine(stage, "keep")));
    }

    [Theory]
    [InlineData(".git")]
    [InlineData("fixture.slnx")]
    [InlineData("fixture.csproj")]
    public void SourceCheckoutAndBuildOutputAreAlwaysRefused(string marker)
    {
        File.WriteAllText(PathInFixture(marker), "fixture");
        var target = PathInFixture("bin");
        Directory.CreateDirectory(target);
        File.WriteAllText(Path.Combine(target, UpdatePackage.ExecutableName), "fake, never executable");
        Assert.Throws<IOException>(() => UpdatePackage.ValidateInstallDirectory(target));
    }

    private (string Target, string Stage, string Script, JsonObject Plan, ProtectedUpdateWorkspace Workspace) PrepareFixture(bool includeOverlay = false)
    {
        // A new, random scratch tree beneath the volume root provides a trustworthy ancestor chain.
        // Never use Program Files, ProgramData, or an actual installation as a test target.
        var fixtureRoot = Path.Combine(Path.GetPathRoot(root)!, "RM-updater-fixture-" + Guid.NewGuid().ToString("N"));
        guards.Add(UpdatePathGuard.CreateDirectory(fixtureRoot));
        protectedFixtures.Add(fixtureRoot);
        var target = Path.Combine(fixtureRoot, "installed");
        guards.Add(UpdatePathGuard.CreateDirectory(target));
        var workspace = ProtectedUpdateWorkspace.Create(Path.Combine(fixtureRoot, "protected"));
        guards.Add(workspace);
        var job = workspace.DirectoryPath;
        var stage = Path.Combine(job, "stage");
        Directory.CreateDirectory(stage);
        foreach (var name in new[] { UpdatePackage.ExecutableName, "a.dll", "z.dll" }.Concat(includeOverlay ? ["FrameOverlay.exe"] : Array.Empty<string>()))
        {
            File.WriteAllText(Path.Combine(target, name), "old " + name);
            File.WriteAllText(Path.Combine(stage, name), "new " + name);
        }
        File.WriteAllText(Path.Combine(stage, "new.dll"), "new component");
        File.WriteAllText(Path.Combine(target, "settings.json"), "keep settings");
        Directory.CreateDirectory(Path.Combine(target, "Recordings"));
        File.WriteAllText(Path.Combine(target, "Recordings/user.jsonl"), "keep recording");
        resultPath = Path.Combine(job, "result.json");
        var script = UpdateInstaller.Prepare(stage, target, job, resultPath);
        var plan = JsonNode.Parse(File.ReadAllText(Path.Combine(job, "plan.json")))!.AsObject();
        plan["ParentId"] = int.MaxValue; // This fixture has no running app.
        // Make failure injection order deterministic.
        // Overlay goes last to exercise rollback after earlier replacements when its file is locked.
        plan["Files"] = new JsonArray(plan["Files"]!.AsArray().OrderBy(node => node!["Path"]!.GetValue<string>() == "FrameOverlay.exe" ? 1 : 0)
            .ThenBy(node => node!["Path"]!.GetValue<string>(), StringComparer.Ordinal)
            .Select(node => node!.DeepClone()).ToArray());
        SavePlan(script, plan);
        // Only OS-facing presentation/restart statements are stubbed. Transaction and process wait execute unchanged.
        foreach (var scriptFile in new[] { script, Path.Combine(job, "recover.ps1") })
        {
            var text = File.ReadAllText(scriptFile)
            .Replace("Start-Process -FilePath (Join-Path $plan.Target 'ResponsivenessManager.exe') -WorkingDirectory $plan.Target -ErrorAction Stop | Out-Null",
                "[IO.File]::AppendAllText((Join-Path $PSScriptRoot 'restarts.txt'), 'restart')")
            .Replace("[Windows.Forms.MessageBox]::Show($message, 'Responsiveness Manager update', 'OK', 'Error') | Out-Null",
                "[IO.File]::WriteAllText((Join-Path $PSScriptRoot 'error.txt'), $message)");
            Assert.NotEqual(File.ReadAllText(scriptFile), text);
            Assert.DoesNotContain("Start-Process -FilePath", text);
            Assert.DoesNotContain("MessageBox]::Show", text);
            File.WriteAllText(scriptFile, text);
        }
        return (target, stage, script, plan, workspace);
    }

    private static void SavePlan(string script, JsonObject plan) =>
        File.WriteAllText(Path.Combine(Path.GetDirectoryName(script)!, "plan.json"), plan.ToJsonString());

    private static async Task RunHelper(string script)
    {
        var start = UpdateInstaller.CreateStartInfo(script);
        start.RedirectStandardError = true;
        using var process = Process.Start(start)!;
        var errors = process.StandardError.ReadToEndAsync();
        var directory = Path.GetDirectoryName(script)!;
        using var timeout = new CancellationTokenSource(HelperProcessBudget);
        try
        {
            await process.WaitForExitAsync(timeout.Token);
            Assert.True(process.ExitCode == 0, await errors.WaitAsync(timeout.Token));
            using var watchdog = OpenFixtureWatchdog(directory);
            if (watchdog is not null) await watchdog.WaitForExitAsync(timeout.Token);
        }
        catch (OperationCanceledException exception)
        {
            throw new TimeoutException("Fixture helper exceeded its bounded process budget.\n" + HelperDiagnostics(directory), exception);
        }
        finally
        {
            await StopFixtureInstallerAndWatchdog(process, directory);
        }
    }

    private static async Task StopFixtureInstallerAndWatchdog(Process installer, string directory)
    {
        await StopFixtureProcess(installer, entireProcessTree: true);
        using var watchdog = OpenFixtureWatchdog(directory);
        if (watchdog is not null) await StopFixtureProcess(watchdog, entireProcessTree: true);
    }

    private static Process? OpenFixtureWatchdog(string directory)
    {
        var id = Path.Combine(directory, "watchdog-id");
        var started = Path.Combine(directory, "watchdog-started");
        if (!File.Exists(id) || !File.Exists(started)) return null;
        Process? process = null;
        try
        {
            process = Process.GetProcessById(int.Parse(File.ReadAllText(id)));
            // A PID-only lookup must never kill a recycled, unrelated process.
            if (process.StartTime.ToUniversalTime().Ticks.ToString(System.Globalization.CultureInfo.InvariantCulture) != File.ReadAllText(started))
            {
                process.Dispose();
                return null;
            }
            return process;
        }
        catch (ArgumentException) { process?.Dispose(); return null; }
    }

    private static string HelperDiagnostics(string directory) =>
        string.Join("\n", Directory.EnumerateFiles(directory, "helper-*.log")
            .Concat(Directory.EnumerateFiles(directory, "result.json"))
            .Select(path =>
            {
                try { return Path.GetFileName(path) + ":\n" + File.ReadAllText(path); }
                catch (IOException exception) { return Path.GetFileName(path) + ": diagnostic currently unavailable: " + exception.Message; }
            }));

    private JsonElement Result()
    {
        var result = JsonDocument.Parse(File.ReadAllText(resultPath!)).RootElement.Clone();
        return result;
    }

    private static UpdateTransaction BeginTransaction(string job, string target, JsonObject plan) =>
        UpdateTransaction.Begin(job, target,
            plan["Files"]!.AsArray().Select(file => file!["Path"]!.GetValue<string>()).ToArray(),
            plan["Files"]!.AsArray().Select(file => file!["Hash"]!.GetValue<string>()).ToArray());

    [Fact]
    public async Task SlowProtectedBootstrapDoesNotConsumeStartupProtocolDeadline()
    {
        var fixture = PrepareFixture();
        var job = fixture.Workspace.DirectoryPath;
        using (var transaction = BeginTransaction(job, fixture.Target, fixture.Plan))
            transaction.Install(0, fixture.Stage);
        Inject(Path.Combine(job, "recover.ps1"), "Add-Type -TypeDefinition $guardSource ",
            "Start-Sleep -Seconds 6\nAdd-Type -TypeDefinition $guardSource ");
        try
        {
            Assert.True(UpdateInstaller.StartPendingRecovery(fixture.Target, Path.GetDirectoryName(job)!, TimeSpan.FromSeconds(3)));
            Assert.False(File.Exists(Path.Combine(job, "restarts.txt")));
            Assert.True(File.Exists(Path.Combine(fixture.Target, UpdateTransaction.MarkerName)));
        }
        finally { await CancelStartupWorkers(job); }
    }

    [Fact]
    public async Task BootstrapTimeoutIsBoundedAndNeverAuthorizesLateRecovery()
    {
        var fixture = PrepareFixture();
        var job = fixture.Workspace.DirectoryPath;
        using (var transaction = BeginTransaction(job, fixture.Target, fixture.Plan))
            transaction.Install(0, fixture.Stage);
        Inject(Path.Combine(job, "recover.ps1"), "Add-Type -TypeDefinition $guardSource ",
            "while (-not [IO.File]::Exists([IO.Path]::Combine($PSScriptRoot, ('startup-' + $StartupToken + '.cancel')))) " +
            "{ [Threading.Thread]::Sleep(25) }\nAdd-Type -TypeDefinition $guardSource ");
        try
        {
            var error = Assert.Throws<IOException>(() => UpdateInstaller.StartPendingRecovery(fixture.Target,
                Path.GetDirectoryName(job)!, TimeSpan.FromSeconds(3), bootstrapTimeout: TimeSpan.FromMilliseconds(250)));
            Assert.Contains("timed out (bootstrapped)", error.Message);
            Assert.Empty(Directory.GetFiles(job, "*.authorized"));
        }
        finally { await CancelStartupWorkers(job); }
        Assert.False(File.Exists(Path.Combine(job, "restarts.txt")));
        Assert.True(File.Exists(Path.Combine(fixture.Target, UpdateTransaction.MarkerName)));
        Assert.Equal("new " + UpdatePackage.ExecutableName,
            File.ReadAllText(Path.Combine(fixture.Target, UpdatePackage.ExecutableName)));
    }

    [Theory]
    [InlineData("ready")]
    [InlineData("exits")]
    [InlineData("exits after ready")]
    [InlineData("no ready")]
    [InlineData("no accepted")]
    public async Task StartupRecoveryRequiresFreshLiveAcknowledgmentBeforeAuthorizingExit(string mode)
    {
        var fixture = PrepareFixture();
        var job = fixture.Workspace.DirectoryPath;
        using (var transaction = BeginTransaction(job, fixture.Target, fixture.Plan))
            transaction.Install(0, fixture.Stage);
        var recovery = Path.Combine(job, "recover.ps1");
        // A stale watchdog or previous startup acknowledgment must never authorize this attempt.
        File.WriteAllText(Path.Combine(job, "watchdog-ready"), "ready");
        File.WriteAllText(Path.Combine(job, "startup-" + Guid.NewGuid().ToString("N") + ".ready"), "ready");
        if (mode == "exits")
            Inject(recovery, "$guardSource = @'", "throw 'fixture bootstrap failure'\n$guardSource = @'");
        else if (mode == "exits after ready")
            Inject(recovery, "[IO.File]::WriteAllText(($attempt + '.ready'), $acknowledgment)",
                "[IO.File]::WriteAllText(($attempt + '.ready'), $acknowledgment); throw 'fixture failed after readiness'");
        else if (mode == "no ready")
            Inject(recovery, "[IO.File]::WriteAllText(($attempt + '.ready'), $acknowledgment)", "# fixture suppresses readiness");
        else if (mode == "no accepted")
            Inject(recovery, "[IO.File]::WriteAllText(($attempt + '.accepted'), $acknowledgment)", "$null = $identity");
        if (mode is "no ready" or "no accepted")
            Inject(recovery, "Add-Type -TypeDefinition $guardSource ", "Start-Sleep -Seconds 6\nAdd-Type -TypeDefinition $guardSource ");
        try
        {
            if (mode == "ready")
                Assert.True(UpdateInstaller.StartPendingRecovery(fixture.Target, Path.GetDirectoryName(job)!, TimeSpan.FromSeconds(15)));
            else
            {
                var error = Assert.Throws<IOException>(() =>
                    UpdateInstaller.StartPendingRecovery(fixture.Target, Path.GetDirectoryName(job)!, TimeSpan.FromSeconds(4)));
                Assert.Contains("Recovery helper", error.Message);
                Assert.Contains(mode.StartsWith("exits", StringComparison.Ordinal) ? "exited" : "timed out", error.Message);
                if (mode == "no ready") Assert.Contains("timed out (ready)", error.Message);
                if (mode == "no accepted") Assert.Contains("timed out (accepted)", error.Message);
                if (mode == "exits") Assert.Contains("fixture bootstrap failure", error.Message);
            }
            var attempt = Path.ChangeExtension(Assert.Single(Directory.GetFiles(job, "startup-*.worker")), null);
            Assert.Equal(mode == "ready", File.Exists(attempt + ".authorized"));
            if (mode == "ready")
            {
                Assert.True(File.Exists(attempt + ".ready"));
                Assert.True(File.Exists(attempt + ".accepted"));
            }
            // The test runner remains alive: even a successful handoff cannot restore files yet.
            Assert.Equal("new " + UpdatePackage.ExecutableName,
                File.ReadAllText(Path.Combine(fixture.Target, UpdatePackage.ExecutableName)));
            Assert.True(File.Exists(Path.Combine(fixture.Target, UpdateTransaction.MarkerName)));
            Assert.False(File.Exists(Path.Combine(job, "restarts.txt")));
        }
        finally
        {
            await CancelStartupWorkers(job);
        }
        Assert.False(File.Exists(Path.Combine(job, "restarts.txt")));
        Assert.True(File.Exists(Path.Combine(fixture.Target, UpdateTransaction.MarkerName)));
    }

    private static async Task CancelStartupWorkers(string job)
    {
        foreach (var record in Directory.GetFiles(job, "startup-*.worker"))
        {
            File.WriteAllText(Path.ChangeExtension(record, ".cancel"), "cancel");
            var identity = JsonNode.Parse(File.ReadAllText(record))!;
            try
            {
                using var worker = Process.GetProcessById(identity["Id"]!.GetValue<int>());
                Assert.Equal(identity["Started"]!.GetValue<long>(), worker.StartTime.ToUniversalTime().Ticks);
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(UpdateInstaller.HelperBootstrapTimeoutSeconds + 10));
                try { await worker.WaitForExitAsync(timeout.Token); }
                finally { await StopFixtureProcess(worker, entireProcessTree: true); }
            }
            catch (ArgumentException) { } // Already reaped.
        }
    }

    [Theory]
    [InlineData("InstalledPendingRestart")]
    [InlineData("Completed")]
    [InlineData("RolledBackPendingRestart")]
    [InlineData("RolledBack")]
    public async Task CoherentRecoveryDecisionKeepsAlreadyStartedAppAliveInsteadOfLosingRestart(string state)
    {
        var fixture = PrepareFixture();
        var job = fixture.Workspace.DirectoryPath;
        using (var transaction = BeginTransaction(job, fixture.Target, fixture.Plan))
        {
            for (var index = 0; index < fixture.Plan["Files"]!.AsArray().Count; index++)
                transaction.Install(index, fixture.Stage);
            if (state.StartsWith("RolledBack", StringComparison.Ordinal)) transaction.Rollback();
            else transaction.CommitFiles();
        }
        // Model termination after saving a terminal state but before deleting its claim.
        var journal = Path.Combine(job, UpdateTransaction.JournalName);
        var snapshot = JsonNode.Parse(File.ReadAllText(journal))!;
        snapshot["State"] = state;
        File.WriteAllText(journal, snapshot.ToJsonString());
        try
        {
            Assert.False(UpdateInstaller.StartPendingRecovery(fixture.Target, Path.GetDirectoryName(job)!, TimeSpan.FromSeconds(15)));
            var record = Assert.Single(Directory.GetFiles(job, "startup-*.worker"));
            Assert.EndsWith(":continue", File.ReadAllText(Path.ChangeExtension(record, ".ready")));
            Assert.EndsWith(":continue", File.ReadAllText(Path.ChangeExtension(record, ".accepted")));
            Assert.False(File.Exists(Path.Combine(fixture.Target, UpdateTransaction.MarkerName)));
            Assert.Equal((state.StartsWith("RolledBack", StringComparison.Ordinal) ? "old " : "new ") + "a.dll",
                File.ReadAllText(Path.Combine(fixture.Target, "a.dll")));
            Assert.False(File.Exists(Path.Combine(job, "restarts.txt")));
        }
        finally { await CancelStartupWorkers(job); }
    }

    [Fact]
    public async Task StartupWaitsForInstallerCompletionAndToleratesClaimDisappearing()
    {
        var fixture = PrepareFixture();
        var job = fixture.Workspace.DirectoryPath;
        var transaction = BeginTransaction(job, fixture.Target, fixture.Plan);
        Task<bool>? startup = null;
        try
        {
            for (var index = 0; index < fixture.Plan["Files"]!.AsArray().Count; index++)
                transaction.Install(index, fixture.Stage);
            transaction.CommitFiles();
            // The updater still owns its lock while Start-App creates the new startup process.
            var blocked = Assert.ThrowsAny<Exception>(() => UpdateTransaction.FindActiveJob(fixture.Target));
            Assert.True(UpdateTransaction.IsSharingViolation(blocked));
            var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            startup = Task.Run(() =>
            {
                entered.SetResult();
                return UpdateInstaller.StartPendingRecovery(fixture.Target, Path.GetDirectoryName(job)!, TimeSpan.FromSeconds(15));
            });
            await entered.Task;
            await Task.Delay(250);
            Assert.False(startup.IsCompleted);
            transaction.Complete(); // Removes the claim after startup has already observed it.
        }
        finally { transaction.Dispose(); }
        Assert.NotNull(startup);
        Assert.False(await startup);
        Assert.Empty(Directory.GetFiles(job, "startup-*.worker"));
        Assert.Equal("", UpdateTransaction.FindActiveJob(fixture.Target));
        Assert.Equal("new a.dll", File.ReadAllText(Path.Combine(fixture.Target, "a.dll")));
        Assert.False(File.Exists(Path.Combine(job, "restarts.txt")));
    }

    [Fact]
    public async Task ClaimRemovedBetweenStartupLookupAndHelperReadContinuesWithoutLosingApp()
    {
        var fixture = PrepareFixture();
        var job = fixture.Workspace.DirectoryPath;
        using (var transaction = BeginTransaction(job, fixture.Target, fixture.Plan))
        {
            for (var index = 0; index < fixture.Plan["Files"]!.AsArray().Count; index++)
                transaction.Install(index, fixture.Stage);
            transaction.CommitFiles();
        }
        const string open = "$transaction = [ResponsivenessManager.Core.Updates.UpdateTransaction]::OpenStartupRecovery($PSScriptRoot, $plan.Target)";
        Inject(Path.Combine(job, "recover.ps1"), open,
            "[IO.File]::WriteAllText((Join-Path $PSScriptRoot 'lookup-paused'),'ready'); " +
            "while (-not [IO.File]::Exists((Join-Path $PSScriptRoot 'resume-lookup'))) { Start-Sleep -Milliseconds 50 }; " + open);
        var startup = Task.Run(() =>
            UpdateInstaller.StartPendingRecovery(fixture.Target, Path.GetDirectoryName(job)!, TimeSpan.FromSeconds(15)));
        try
        {
            using var timeout = new CancellationTokenSource(HelperProcessBudget);
            while (!File.Exists(Path.Combine(job, "lookup-paused")))
            {
                if (startup.IsCompleted) { await startup; Assert.Fail("Startup exited before the lookup barrier."); }
                await Task.Delay(50, timeout.Token);
            }
            // A competing watchdog finishes after the app's initial lookup, before its helper reads.
            using (var completion = UpdateTransaction.OpenRecovery(job, fixture.Target)) completion.Complete();
            Assert.False(File.Exists(Path.Combine(fixture.Target, UpdateTransaction.MarkerName)));
            File.WriteAllText(Path.Combine(job, "resume-lookup"), "resume");
            Assert.False(await startup);
            Assert.Equal("new a.dll", File.ReadAllText(Path.Combine(fixture.Target, "a.dll")));
            Assert.False(File.Exists(Path.Combine(job, "restarts.txt")));
        }
        finally
        {
            File.WriteAllText(Path.Combine(job, "resume-lookup"), "resume");
            try { await startup; }
            finally { await CancelStartupWorkers(job); }
        }
    }

    private static void Inject(string script, string needle, string replacement)
    {
        var text = File.ReadAllText(script);
        Assert.Single(System.Text.RegularExpressions.Regex.Matches(text,
            System.Text.RegularExpressions.Regex.Escape(needle)).Cast<System.Text.RegularExpressions.Match>());
        File.WriteAllText(script, text.Replace(needle, replacement));
    }

    private static async Task WaitForCheckpoint(Process process, string directory)
    {
        using var timeout = new CancellationTokenSource(HelperProcessBudget);
        try
        {
            while (!File.Exists(Path.Combine(directory, "checkpoint")))
            {
                Assert.False(process.HasExited, "Worker exited before checkpoint.\n" + HelperDiagnostics(directory));
                await Task.Delay(50, timeout.Token);
            }
        }
        catch (OperationCanceledException exception) { throw new TimeoutException("Worker never reached checkpoint.\n" + HelperDiagnostics(directory), exception); }
    }

    private static async Task StopFixtureProcess(Process process, bool entireProcessTree = false)
    {
        try { if (!process.HasExited) process.Kill(entireProcessTree); }
        catch (InvalidOperationException) when (process.HasExited) { }
        await process.WaitForExitAsync();
    }

    [Fact]
    public async Task FixtureCleanupReapsWatchdogEvenBeforeCheckpointAndReadiness()
    {
        var fixture = PrepareFixture();
        var job = fixture.Workspace.DirectoryPath;
        // Model the hosted failure: installer is waiting on a watchdog still bootstrapping.
        Inject(Path.Combine(job, "recover.ps1"), "Add-Type -TypeDefinition $guardSource ",
            "while ($true) { [Threading.Thread]::Sleep(100) }\nAdd-Type -TypeDefinition $guardSource ");
        using var installer = Process.Start(UpdateInstaller.CreateStartInfo(fixture.Script))!;
        Process? watchdog = null;
        try
        {
            using var timeout = new CancellationTokenSource(HelperProcessBudget);
            while (!File.Exists(Path.Combine(job, "watchdog-started")))
            {
                Assert.False(installer.HasExited, HelperDiagnostics(job));
                await Task.Delay(50, timeout.Token);
            }
            watchdog = OpenFixtureWatchdog(job);
            Assert.NotNull(watchdog);
            Assert.False(watchdog.HasExited);
            Assert.False(File.Exists(Path.Combine(job, "ready")));
            Assert.False(File.Exists(Path.Combine(job, "checkpoint")));
        }
        finally { await StopFixtureInstallerAndWatchdog(installer, job); }
        Assert.True(installer.HasExited);
        Assert.NotNull(watchdog);
        Assert.True(watchdog.HasExited);
        watchdog.Dispose();
    }

    [Theory]
    [InlineData("snapshot", false)]
    [InlineData("applying", false)]
    [InlineData("committed", true)]
    public async Task AbruptInstallerTerminationIsRecoveredByIndependentWatchdog(string point, bool keepUpdated)
    {
        var fixture = PrepareFixture();
        var job = fixture.Workspace.DirectoryPath;
        const string pause = "[IO.File]::WriteAllText((Join-Path $PSScriptRoot 'checkpoint'),'ready'); Start-Sleep -Seconds 60";
        if (point == "snapshot")
            Inject(fixture.Script, "WriteAtomic(transaction.JournalPath, transaction.snapshot);",
                "File.WriteAllText(System.IO.Path.Combine(transaction.job, \"checkpoint\"), \"ready\"); " +
                "System.Threading.Thread.Sleep(60000); WriteAtomic(transaction.JournalPath, transaction.snapshot);");
        else if (point == "applying")
            Inject(fixture.Script, "$transaction.Install($fileIndex, $plan.Stage)",
                "$transaction.Install($fileIndex, $plan.Stage); if ($fileIndex -eq 2) { " + pause + " }");
        else
            Inject(fixture.Script, "$transaction.CommitFiles()", "$transaction.CommitFiles(); " + pause);

        using var installer = Process.Start(UpdateInstaller.CreateStartInfo(fixture.Script))!;
        Process? watchdog = null;
        try
        {
            await WaitForCheckpoint(installer, job);
            watchdog = Process.GetProcessById(int.Parse(File.ReadAllText(Path.Combine(job, "watchdog-id"))));
            Assert.Equal(File.ReadAllText(Path.Combine(job, "watchdog-started")),
                watchdog.StartTime.ToUniversalTime().Ticks.ToString(System.Globalization.CultureInfo.InvariantCulture));
            if (point == "applying")
            {
                Assert.Equal("new a.dll", File.ReadAllText(Path.Combine(fixture.Target, "a.dll")));
                Assert.True(File.Exists(Path.Combine(fixture.Target, "new.dll")));
                Assert.Equal("old z.dll", File.ReadAllText(Path.Combine(fixture.Target, "z.dll")));
            }
            await StopFixtureProcess(installer); // Deliberately leave its independent watchdog alive.
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            await watchdog.WaitForExitAsync(timeout.Token);
            foreach (var name in new[] { UpdatePackage.ExecutableName, "a.dll", "z.dll" })
                Assert.Equal((keepUpdated ? "new " : "old ") + name, File.ReadAllText(Path.Combine(fixture.Target, name)));
            Assert.Equal(keepUpdated, File.Exists(Path.Combine(fixture.Target, "new.dll")));
            Assert.Equal("keep settings", File.ReadAllText(Path.Combine(fixture.Target, "settings.json")));
            Assert.Equal("keep recording", File.ReadAllText(Path.Combine(fixture.Target, "Recordings/user.jsonl")));
            Assert.False(File.Exists(Path.Combine(fixture.Target, UpdateTransaction.MarkerName)));
            Assert.True(File.Exists(Path.Combine(job, "restarts.txt")));
            Assert.Equal(keepUpdated, Result().GetProperty("Success").GetBoolean());
        }
        finally
        {
            await StopFixtureInstallerAndWatchdog(installer, job);
            watchdog?.Dispose();
        }
    }

    [Fact]
    public async Task StandaloneRecoverySurvivesItsOwnTerminationWithoutApplicationBinaries()
    {
        var fixture = PrepareFixture();
        var job = fixture.Workspace.DirectoryPath;
        using (var transaction = BeginTransaction(job, fixture.Target, fixture.Plan))
            for (var index = 0; index < fixture.Plan["Files"]!.AsArray().Count; index++)
                transaction.Install(index, fixture.Stage);
        File.Delete(Path.Combine(fixture.Target, UpdatePackage.ExecutableName)); // App cannot start.
        File.Delete(Path.Combine(fixture.Target, "a.dll"));
        Assert.Equal(job, UpdateTransaction.FindActiveJob(fixture.Target));
        var recovery = Path.Combine(job, "recover.ps1");
        var originalScript = File.ReadAllText(recovery);
        Inject(recovery, "DeleteTemporary(Temporary(index, true));",
            "DeleteTemporary(Temporary(index, true)); if (index == 1) { " +
            "File.WriteAllText(System.IO.Path.Combine(job, \"checkpoint\"), \"ready\"); System.Threading.Thread.Sleep(60000); }");
        using (var worker = Process.Start(UpdateInstaller.CreateRecoveryStartInfo(job))!)
        {
            try
            {
                await WaitForCheckpoint(worker, job);
                Assert.Equal("old a.dll", File.ReadAllText(Path.Combine(fixture.Target, "a.dll")));
                Assert.False(File.Exists(Path.Combine(fixture.Target, UpdatePackage.ExecutableName)));
            }
            finally { await StopFixtureProcess(worker); }
        }
        // Wait for Windows to finish closing handles after it signals process termination.
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (true)
        {
            try
            {
                using var scriptLease = File.Open(recovery, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
                using var targetLease = File.Open(Path.Combine(fixture.Target, ".rm-update.lock"), FileMode.Open, FileAccess.ReadWrite, FileShare.None);
                break;
            }
            catch (IOException) when (DateTime.UtcNow < deadline) { await Task.Delay(50); }
        }
        File.WriteAllText(recovery, originalScript);
        await RunHelper(recovery);
        foreach (var name in new[] { UpdatePackage.ExecutableName, "a.dll", "z.dll" })
            Assert.Equal("old " + name, File.ReadAllText(Path.Combine(fixture.Target, name)));
        Assert.False(File.Exists(Path.Combine(fixture.Target, "new.dll")));
        Assert.Equal("old a.dll", File.ReadAllText(Path.Combine(job, "backup", "a.dll")));
        Assert.False(File.Exists(Path.Combine(fixture.Target, UpdateTransaction.MarkerName)));
        Assert.True(File.Exists(Path.Combine(job, "restarts.txt")));
        var restartCount = File.ReadAllText(Path.Combine(job, "restarts.txt"));
        await RunHelper(recovery); // A finalized job cannot roll back again or duplicate the app.
        Assert.Equal(restartCount, File.ReadAllText(Path.Combine(job, "restarts.txt")));
    }

    [Theory]
    [InlineData("journal")]
    [InlineData("missing journal")]
    [InlineData("backup")]
    public async Task DamagedRecoveryDataFailsClosedAndRetainsClaimWithoutRestart(string damage)
    {
        var fixture = PrepareFixture();
        var job = fixture.Workspace.DirectoryPath;
        using (var transaction = BeginTransaction(job, fixture.Target, fixture.Plan))
            transaction.Install(0, fixture.Stage);
        if (damage == "journal") File.WriteAllText(Path.Combine(job, UpdateTransaction.JournalName), "{");
        else if (damage == "missing journal") File.Delete(Path.Combine(job, UpdateTransaction.JournalName));
        else File.WriteAllText(Path.Combine(job, "backup", "a.dll"), "corrupt");
        await RunHelper(Path.Combine(job, "recover.ps1"));
        Assert.False(Result().GetProperty("Success").GetBoolean());
        Assert.Contains("INCOMPLETE", Result().GetProperty("Message").GetString());
        Assert.True(File.Exists(Path.Combine(fixture.Target, UpdateTransaction.MarkerName)));
        Assert.False(File.Exists(Path.Combine(job, "restarts.txt")));
        Assert.Equal("new " + UpdatePackage.ExecutableName,
            File.ReadAllText(Path.Combine(fixture.Target, UpdatePackage.ExecutableName)));
    }

    [Fact]
    public void ActiveClaimBlocksOtherJobsAndRunningAppBlocksPartialRecovery()
    {
        var fixture = PrepareFixture();
        var job = fixture.Workspace.DirectoryPath;
        using (var transaction = BeginTransaction(job, fixture.Target, fixture.Plan))
            transaction.Install(0, fixture.Stage);
        using var next = ProtectedUpdateWorkspace.Create(Path.GetDirectoryName(job)!);
        Assert.Throws<IOException>(() => BeginTransaction(next.DirectoryPath, fixture.Target, fixture.Plan));
        Assert.Throws<IOException>(() => UpdateTransaction.OpenRecovery(job, fixture.Target, appRunning: true));
        Assert.Equal(job, UpdateTransaction.FindActiveJob(fixture.Target));
        using (var recovered = UpdateTransaction.OpenRecovery(job, fixture.Target)) recovered.Complete();
        // A superseded completed job must not be used to overwrite a newer installation.
        using (var updated = BeginTransaction(next.DirectoryPath, fixture.Target, fixture.Plan))
        {
            for (var index = 0; index < fixture.Plan["Files"]!.AsArray().Count; index++)
                updated.Install(index, fixture.Stage);
            updated.CommitFiles();
            updated.Complete();
        }
        using (var old = UpdateTransaction.OpenRecovery(job, fixture.Target))
            Assert.Throws<IOException>(old.Rollback);
        Assert.Equal("new a.dll", File.ReadAllText(Path.Combine(fixture.Target, "a.dll")));
        Assert.False(File.Exists(Path.Combine(fixture.Target, UpdateTransaction.MarkerName)));
    }

    [Fact]
    public async Task InstallerReplacesBacksUpPreservesDataAndRequestsRestart()
    {
        var fixture = PrepareFixture();
        await RunHelper(fixture.Script);
        Assert.True(Result().GetProperty("Success").GetBoolean(), Result().GetProperty("Message").GetString());
        Assert.Equal("new a.dll", File.ReadAllText(Path.Combine(fixture.Target, "a.dll")));
        Assert.Equal("old a.dll", File.ReadAllText(Path.Combine(fixture.Plan["Backup"]!.GetValue<string>(), "a.dll")));
        Assert.Equal("keep settings", File.ReadAllText(Path.Combine(fixture.Target, "settings.json")));
        Assert.Equal("keep recording", File.ReadAllText(Path.Combine(fixture.Target, "Recordings/user.jsonl")));
        Assert.True(File.Exists(Path.Combine(Path.GetDirectoryName(fixture.Script)!, "restarts.txt")));
        Assert.False(Directory.Exists(fixture.Stage));
    }

    [Fact]
    public async Task LockedFileRollsBackEarlierReplacementsAndNewComponents()
    {
        var fixture = PrepareFixture();
        using (File.Open(Path.Combine(fixture.Target, "z.dll"), FileMode.Open, FileAccess.Read, FileShare.Read))
            await RunHelper(fixture.Script);
        Assert.False(Result().GetProperty("Success").GetBoolean());
        Assert.True(Result().GetProperty("Message").GetString()!.Contains("Previous application files restored"), Result().GetProperty("Message").GetString());
        Assert.Equal("old a.dll", File.ReadAllText(Path.Combine(fixture.Target, "a.dll")));
        Assert.True(File.Exists(Path.Combine(Path.GetDirectoryName(fixture.Script)!, "restarts.txt")));
        Assert.Equal("old z.dll", File.ReadAllText(Path.Combine(fixture.Target, "z.dll")));
        Assert.False(File.Exists(Path.Combine(fixture.Target, "new.dll")));
        Assert.True(File.Exists(Path.Combine(Path.GetDirectoryName(fixture.Script)!, "restarts.txt")));
    }

    [Fact]
    public async Task LockedOverlayRollsBackAllEarlierReplacementsWithoutForceKilling()
    {
        var fixture = PrepareFixture(includeOverlay: true);
        Assert.Equal("FrameOverlay.exe", fixture.Plan["Files"]!.AsArray().Last()!["Path"]!.GetValue<string>());
        using (var overlay = File.Open(Path.Combine(fixture.Target, "FrameOverlay.exe"), FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            await RunHelper(fixture.Script);
            Assert.False(Result().GetProperty("Success").GetBoolean());
            Assert.Contains("Previous application files restored", Result().GetProperty("Message").GetString());
            Assert.True(overlay.CanRead); // The updater never terminates the lock owner.
            foreach (var name in new[] { UpdatePackage.ExecutableName, "a.dll", "z.dll", "FrameOverlay.exe" })
                Assert.Equal("old " + name, File.ReadAllText(Path.Combine(fixture.Target, name)));
            Assert.False(File.Exists(Path.Combine(fixture.Target, "new.dll")));
            Assert.False(File.Exists(Path.Combine(fixture.Target, UpdateTransaction.MarkerName)));
            Assert.Equal("keep settings", File.ReadAllText(Path.Combine(fixture.Target, "settings.json")));
            Assert.Equal("keep recording", File.ReadAllText(Path.Combine(fixture.Target, "Recordings/user.jsonl")));
        }
    }

    [Fact]
    public async Task InstallerWaitsForOverlayShutdownThenUpdatesBundledExecutable()
    {
        var fixture = PrepareFixture(includeOverlay: true);
        // Stub process discovery only: exercise the real bounded wait and subsequent transaction.
        Inject(fixture.Script, "function Test-OverlayRunning {",
            "function Test-OverlayRunning { $script:overlayPolls++; " +
            "[IO.File]::WriteAllText((Join-Path $PSScriptRoot 'overlay-polls'), $script:overlayPolls.ToString()); " +
            "return $script:overlayPolls -le 3;");
        await RunHelper(fixture.Script);
        Assert.True(Result().GetProperty("Success").GetBoolean(), Result().GetProperty("Message").GetString());
        Assert.Equal("4", File.ReadAllText(Path.Combine(fixture.Workspace.DirectoryPath, "overlay-polls")));
        Assert.Equal("new FrameOverlay.exe", File.ReadAllText(Path.Combine(fixture.Target, "FrameOverlay.exe")));
    }

    [Fact]
    public async Task OverlayShutdownTimeoutLeavesInstallationUntouched()
    {
        var fixture = PrepareFixture(includeOverlay: true);
        Inject(fixture.Script, "function Test-OverlayRunning {", "function Test-OverlayRunning { return $true;");
        Inject(fixture.Script, "$overlayDeadline = [DateTime]::UtcNow.AddSeconds(30)",
            "$overlayDeadline = [DateTime]::UtcNow.AddMilliseconds(50)");
        await RunHelper(fixture.Script);
        Assert.False(Result().GetProperty("Success").GetBoolean());
        Assert.Contains("FrameOverlay did not exit", Result().GetProperty("Message").GetString());
        Assert.Contains("not force-killed", Result().GetProperty("Message").GetString());
        foreach (var name in new[] { UpdatePackage.ExecutableName, "a.dll", "z.dll", "FrameOverlay.exe" })
            Assert.Equal("old " + name, File.ReadAllText(Path.Combine(fixture.Target, name)));
        Assert.False(File.Exists(Path.Combine(fixture.Target, "new.dll")));
        Assert.False(File.Exists(Path.Combine(fixture.Workspace.DirectoryPath, UpdateTransaction.JournalName)));
    }

    [Fact]
    public async Task ModifiedStagingIsRejectedBeforeReplacement()
    {
        var fixture = PrepareFixture();
        File.WriteAllText(Path.Combine(fixture.Stage, "a.dll"), "tampered");
        await RunHelper(fixture.Script);
        Assert.False(Result().GetProperty("Success").GetBoolean());
        Assert.Contains("verification failed", Result().GetProperty("Message").GetString());
        Assert.Equal("old a.dll", File.ReadAllText(Path.Combine(fixture.Target, "a.dll")));
        Assert.True(File.Exists(Path.Combine(Path.GetDirectoryName(fixture.Script)!, "restarts.txt")));
    }

    [Fact]
    public async Task HelperRechecksSourceCheckoutGuard()
    {
        var fixture = PrepareFixture();
        File.WriteAllText(Path.Combine(fixture.Target, ".git"), "fixture");
        await RunHelper(fixture.Script);
        Assert.False(Result().GetProperty("Success").GetBoolean());
        Assert.True(Result().GetProperty("Message").GetString()!.Contains("source checkouts"), Result().GetProperty("Message").GetString());
        Assert.Equal("old a.dll", File.ReadAllText(Path.Combine(fixture.Target, "a.dll")));
        Assert.True(File.Exists(Path.Combine(Path.GetDirectoryName(fixture.Script)!, "restarts.txt")));
    }

    [Fact]
    public async Task BackupCollisionBeforeJournalRestartsPreviousApp()
    {
        var fixture = PrepareFixture();
        Directory.CreateDirectory(fixture.Plan["Backup"]!.GetValue<string>());
        await RunHelper(fixture.Script);
        Assert.False(Result().GetProperty("Success").GetBoolean());
        Assert.Contains("backup directory already exists", Result().GetProperty("Message").GetString());
        Assert.True(File.Exists(Path.Combine(Path.GetDirectoryName(fixture.Script)!, "restarts.txt")));
        Assert.Equal("old a.dll", File.ReadAllText(Path.Combine(fixture.Target, "a.dll")));
    }

    [Fact]
    public async Task StagingSecurityFailureBeforeJournalRestartsVerifiedPreviousApp()
    {
        var fixture = PrepareFixture();
        var file = new FileInfo(Path.Combine(fixture.Stage, "a.dll"));
        var acl = System.IO.FileSystemAclExtensions.GetAccessControl(file);
        acl.AddAccessRule(new System.Security.AccessControl.FileSystemAccessRule(
            System.Security.Principal.WindowsIdentity.GetCurrent().User!,
            System.Security.AccessControl.FileSystemRights.Write, System.Security.AccessControl.AccessControlType.Allow));
        System.IO.FileSystemAclExtensions.SetAccessControl(file, acl);
        await RunHelper(fixture.Script);
        Assert.False(Result().GetProperty("Success").GetBoolean());
        Assert.Contains("untrusted principal", Result().GetProperty("Message").GetString());
        Assert.True(File.Exists(Path.Combine(Path.GetDirectoryName(fixture.Script)!, "restarts.txt")));
        Assert.Equal("old a.dll", File.ReadAllText(Path.Combine(fixture.Target, "a.dll")));
    }

    [Fact]
    public async Task ReadyHandshakeTransfersImmutableFileGuardsWithoutAGapAndCancellationDoesNotRestartLiveParent()
    {
        var fixture = PrepareFixture();
        using var parent = Process.GetCurrentProcess();
        fixture.Plan["ParentId"] = parent.Id;
        fixture.Plan["ParentStarted"] = parent.StartTime.ToUniversalTime().Ticks.ToString(System.Globalization.CultureInfo.InvariantCulture);
        SavePlan(fixture.Script, fixture.Plan);
        fixture.Workspace.Seal();
        var helper = RunHelper(fixture.Script);
        var directory = Path.GetDirectoryName(fixture.Script)!;
        try
        {
            using var timeout = new CancellationTokenSource(HelperProcessBudget);
            while (!File.Exists(Path.Combine(directory, "ready")))
            {
                if (helper.IsCompleted) { await helper; Assert.Fail("Helper exited without readiness."); }
                await Task.Delay(50, timeout.Token);
            }
            fixture.Workspace.Dispose(); // The helper now owns the independent guards.
            Assert.ThrowsAny<IOException>(() => File.WriteAllText(fixture.Script, "tampered"));
            Assert.ThrowsAny<IOException>(() => File.Move(Path.Combine(directory, "plan.json"), Path.Combine(directory, "replaced.json")));
        }
        finally
        {
            File.WriteAllText(Path.Combine(directory, "cancel"), "cancel");
            await helper;
        }
        Assert.False(Result().GetProperty("Success").GetBoolean());
        Assert.Contains("cancelled", Result().GetProperty("Message").GetString());
        Assert.False(File.Exists(Path.Combine(directory, "restarts.txt")));
        Assert.Equal("old a.dll", File.ReadAllText(Path.Combine(fixture.Target, "a.dll")));
    }

    [Fact]
    public async Task ShutdownTimeoutNeverReplacesOrRestarts()
    {
        var fixture = PrepareFixture();
        using var parent = Process.GetCurrentProcess();
        fixture.Plan["ParentId"] = parent.Id;
        fixture.Plan["ParentStarted"] = parent.StartTime.ToUniversalTime().Ticks.ToString(System.Globalization.CultureInfo.InvariantCulture);
        SavePlan(fixture.Script, fixture.Plan);
        // Exercise the real timeout branch without holding the test process open for two minutes.
        File.WriteAllText(fixture.Script, File.ReadAllText(fixture.Script).Replace("AddMilliseconds(120000)", "AddMilliseconds(50)"));
        await RunHelper(fixture.Script);
        Assert.False(Result().GetProperty("Success").GetBoolean());
        Assert.Contains("shutdown timed out", Result().GetProperty("Message").GetString());
        Assert.Equal("old a.dll", File.ReadAllText(Path.Combine(fixture.Target, "a.dll")));
        Assert.False(File.Exists(Path.Combine(Path.GetDirectoryName(fixture.Script)!, "restarts.txt")));
    }

    [Fact]
    public async Task RestartLaunchFailureRollsBackAndReportsManualRestartIfFallbackAlsoFails()
    {
        var fixture = PrepareFixture();
        foreach (var script in new[] { fixture.Script, Path.Combine(fixture.Workspace.DirectoryPath, "recover.ps1") })
            File.WriteAllText(script, File.ReadAllText(script).Replace(
                "[IO.File]::AppendAllText((Join-Path $PSScriptRoot 'restarts.txt'), 'restart')", "throw 'fixture restart failure'"));
        await RunHelper(fixture.Script);
        Assert.False(Result().GetProperty("Success").GetBoolean());
        Assert.Contains("Restart of installed update failed", Result().GetProperty("Message").GetString());
        Assert.True(Result().GetProperty("Message").GetString()!.Contains("Previous application files restored"), Result().GetProperty("Message").GetString());
        Assert.Contains("Start ResponsivenessManager.exe manually", Result().GetProperty("Message").GetString());
        Assert.True(File.Exists(Path.Combine(Path.GetDirectoryName(fixture.Script)!, "error.txt")));
        Assert.Equal("old a.dll", File.ReadAllText(Path.Combine(fixture.Target, "a.dll")));
        Assert.False(File.Exists(Path.Combine(fixture.Target, "new.dll")));
    }

    [Fact]
    public async Task RestartLaunchFailureRestoresAndRestartsPreviousApp()
    {
        var fixture = PrepareFixture();
        const string restartStub = "[IO.File]::AppendAllText((Join-Path $PSScriptRoot 'restarts.txt'), 'restart')";
        File.WriteAllText(fixture.Script, File.ReadAllText(fixture.Script).Replace(restartStub,
            "if (-not [IO.File]::Exists((Join-Path $PSScriptRoot 'attempted'))) { " +
            "[IO.File]::WriteAllText((Join-Path $PSScriptRoot 'attempted'), 'first attempt'); throw 'first restart failed' }; " + restartStub));
        await RunHelper(fixture.Script);
        Assert.False(Result().GetProperty("Success").GetBoolean());
        Assert.True(Result().GetProperty("Message").GetString()!.Contains("Previous application files restored"), Result().GetProperty("Message").GetString());
        Assert.Equal("old a.dll", File.ReadAllText(Path.Combine(fixture.Target, "a.dll")));
        Assert.True(File.Exists(Path.Combine(Path.GetDirectoryName(fixture.Script)!, "restarts.txt")));
    }

    [Fact]
    public async Task HelperWaitsForExactParentExitBeforeReplacing()
    {
        var fixture = PrepareFixture();
        var sleeperStart = UpdateInstaller.CreateStartInfo(fixture.Script);
        sleeperStart.ArgumentList.Clear();
        foreach (var argument in new[] { "-NoLogo", "-NoProfile", "-NonInteractive", "-Command", "Start-Sleep -Seconds 30" })
            sleeperStart.ArgumentList.Add(argument);
        using var sleeper = Process.Start(sleeperStart)!;
        fixture.Plan["ParentId"] = sleeper.Id;
        fixture.Plan["ParentStarted"] = sleeper.StartTime.ToUniversalTime().Ticks.ToString(System.Globalization.CultureInfo.InvariantCulture);
        SavePlan(fixture.Script, fixture.Plan);
        var helper = RunHelper(fixture.Script);
        try
        {
            await Task.Delay(1500);
            Assert.False(helper.IsCompleted);
            Assert.Equal("old a.dll", File.ReadAllText(Path.Combine(fixture.Target, "a.dll")));
        }
        finally
        {
            sleeper.Kill();
            await sleeper.WaitForExitAsync();
            await helper;
        }
        Assert.True(Result().GetProperty("Success").GetBoolean(), Result().GetProperty("Message").GetString());
    }
}
