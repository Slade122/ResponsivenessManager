using System.Buffers.Binary;
using System.Diagnostics;
using System.Reflection.PortableExecutable;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using ResponsivenessManager.Core.Collectors;

namespace ResponsivenessManager.Core.ResourceMonitor;

public sealed record PoolTagBinaryMatch(string Path, string Sha256, bool Cached);
public sealed record PoolTagBinaryFile(string Path, long Length, long LastWriteUtcTicks, string Sha256, string[] Tags);
public sealed record PoolTagBinaryCache(int Version, DateTimeOffset Time, string[] SearchedTags, PoolTagBinaryFile[] Files);
public sealed record PoolTagBinaryProgress(int Completed, int Total, string FileName);
public sealed record PoolTagBinaryScanResult(int Scanned, int Reused, int Skipped, string[] Errors, string? SaveError);

public sealed class PoolTagBinaryScanner
{
    private sealed record State(PoolTagBinaryCache? Cache, IReadOnlyDictionary<string, PoolTagBinaryMatch[]> Matches, string? Problem, int Invalidated = 0);
    private static readonly Lazy<PoolTagBinaryScanner> Installed = new(() => new(Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "ResponsivenessManager", "pool-tag-binaries.json")));
    private const long MaximumCacheBytes = 16 * 1024 * 1024;
    private const FileAttributes NotLocal = (FileAttributes)0x441000;
    private readonly string cachePath;
    private State state = new(null, new Dictionary<string, PoolTagBinaryMatch[]>(), null);
    private int scanning;

    public PoolTagBinaryScanner(string cachePath)
    {
        this.cachePath = cachePath;
        Load();
    }

    public static PoolTagBinaryScanner Default => Installed.Value;
    public string CachePath => cachePath;
    public string? Problem => Volatile.Read(ref state).Problem;
    public int CachedFiles => Volatile.Read(ref state).Cache?.Files.Length ?? 0;
    public int InvalidatedFiles => Volatile.Read(ref state).Invalidated;
    public DateTimeOffset? ScanTime => Volatile.Read(ref state).Cache?.Time;
    public IReadOnlyList<PoolTagBinaryMatch> Find(string tag) =>
        Volatile.Read(ref state).Matches.TryGetValue(tag, out var matches) ? matches : [];

    public PoolTagBinaryScanResult ScanLoaded(IReadOnlyList<string> tags, IProgress<PoolTagBinaryProgress>? progress, CancellationToken cancellationToken)
    {
        var images = DriverResolver.GetLoadedImages();
        if (images.Error is { } error) throw new IOException(error);
        var paths = images.Images.Select(image => DriverResolver.ToWin32Path(image.KernelPath) ?? image.KernelPath);
        return Scan(paths, tags, progress, cancellationToken);
    }

    public PoolTagBinaryScanResult Scan(IEnumerable<string> paths, IReadOnlyList<string> tags,
        IProgress<PoolTagBinaryProgress>? progress = null, CancellationToken cancellationToken = default)
    {
        if (Interlocked.CompareExchange(ref scanning, 1, 0) != 0)
            throw new InvalidOperationException("A binary tag scan is already running.");
        try
        {
            var targets = tags.Where(tag => tag.Length is > 0 and <= 4 && tag.All(character => character is >= ' ' and <= '~'))
                .Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
            if (targets.Length == 0) throw new InvalidOperationException("No printable pool tags are available to scan.");
            var lookup = targets.ToDictionary(tag => BinaryPrimitives.ReadUInt32LittleEndian(Encoding.ASCII.GetBytes(tag.PadRight(4))), tag => tag);
            var previous = Volatile.Read(ref state).Cache;
            var previousTargets = previous?.SearchedTags.ToHashSet(StringComparer.Ordinal);
            var covered = previousTargets is not null && targets.All(previousTargets.Contains);
            var cached = previous?.Files.ToDictionary(file => file.Path, StringComparer.OrdinalIgnoreCase) ?? [];
            var images = paths.Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
            var files = new List<PoolTagBinaryFile>();
            var reusedPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var errors = new List<string>();
            var buffer = new byte[1024 * 1024 + 3];
            var scanned = 0;
            var reused = 0;
            var clock = Stopwatch.StartNew();
            long reported = -100;
            for (var index = 0; index < images.Length; index++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var path = images[index];
                try
                {
                    if (!Path.IsPathFullyQualified(path) || (path.StartsWith(@"\\", StringComparison.Ordinal) && !path.StartsWith(@"\\?\", StringComparison.Ordinal)))
                        throw new IOException("Image path could not be resolved to a local file.");
                    var info = LocalFile(path);
                    if (covered && cached.TryGetValue(info.FullName, out var old) && Unchanged(info, old))
                    {
                        files.Add(old);
                        reusedPaths.Add(old.Path);
                        reused++;
                    }
                    else
                    {
                        using var stream = new FileStream(info.FullName, FileMode.Open, FileAccess.Read,
                            FileShare.ReadWrite | FileShare.Delete, 64 * 1024, FileOptions.SequentialScan);
                        using (var pe = new PEReader(stream, PEStreamOptions.LeaveOpen))
                            if (pe.PEHeaders.PEHeader is null) throw new InvalidDataException("Not a PE image.");
                        stream.Position = 0;
                        var result = ScanBytes(stream, lookup, cancellationToken, buffer);
                        var after = LocalFile(path);
                        if (info.Length != after.Length || info.LastWriteTimeUtc != after.LastWriteTimeUtc)
                            throw new IOException("Image changed during the scan.");
                        files.Add(new(info.FullName, info.Length, info.LastWriteTimeUtc.Ticks, result.Hash, result.Tags));
                        scanned++;
                    }
                }
                catch (Exception exception) when (exception is IOException or InvalidDataException or UnauthorizedAccessException or BadImageFormatException or ArgumentException)
                {
                    errors.Add($"{path}: {exception.Message}");
                }
                if (clock.ElapsedMilliseconds - reported >= 100 || index == images.Length - 1)
                {
                    progress?.Report(new(index + 1, images.Length, Path.GetFileName(path)));
                    reported = clock.ElapsedMilliseconds;
                }
            }
            cancellationToken.ThrowIfCancellationRequested();
            if (files.Count == 0) throw new IOException("No binaries could be scanned. " + string.Join(" / ", errors.Take(3)));
            var document = new PoolTagBinaryCache(1, DateTimeOffset.UtcNow, targets, [.. files]);
            string? saveError = null;
            try { Save(document, cancellationToken); }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException)
            {
                saveError = $"Binary scan cache was not saved: {exception.Message}";
            }
            Volatile.Write(ref state, Build(document, false, saveError, reusedPaths));
            return new(scanned, reused, errors.Count, [.. errors], saveError);
        }
        finally { Volatile.Write(ref scanning, 0); }
    }

    internal static (string[] Tags, string Hash) ScanBytes(Stream stream, IReadOnlyDictionary<uint, string> targets,
        CancellationToken cancellationToken, byte[]? buffer = null)
    {
        const int block = 1024 * 1024;
        buffer ??= new byte[block + 3];
        var carry = 0;
        var matches = new HashSet<string>(StringComparer.Ordinal);
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        int read;
        while ((read = stream.Read(buffer, carry, block)) > 0)
        {
            cancellationToken.ThrowIfCancellationRequested();
            hash.AppendData(buffer, carry, read);
            var length = carry + read;
            for (var index = 0; index <= length - 4; index++)
                if (targets.TryGetValue(BinaryPrimitives.ReadUInt32LittleEndian(buffer.AsSpan(index, 4)), out var tag))
                    matches.Add(tag);
            carry = Math.Min(3, length);
            Buffer.BlockCopy(buffer, length - carry, buffer, 0, carry);
        }
        return ([.. matches.Order(StringComparer.Ordinal)], Convert.ToHexString(hash.GetHashAndReset()));
    }

    private void Load()
    {
        try
        {
            if (LocalFile(cachePath).Length > MaximumCacheBytes) throw new InvalidDataException("Cache exceeds the supported size.");
            var document = JsonSerializer.Deserialize(File.ReadAllText(cachePath), PoolTagBinaryJsonContext.Default.PoolTagBinaryCache);
            if (document is not { Version: 1, Files: not null, SearchedTags: not null })
                throw new InvalidDataException("Unsupported or incomplete binary tag cache.");
            if (document.SearchedTags.Any(tag => tag is null))
                throw new InvalidDataException("Malformed cached tag list.");
            var valid = new List<PoolTagBinaryFile>();
            var rejected = new List<string>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var file in document.Files)
            {
                if (file is null || file.Path is null || file.Tags is null || file.Sha256 is null ||
                    file.Sha256.Length != 64 || file.Tags.Any(tag => tag is null) || !seen.Add(file.Path))
                    throw new InvalidDataException("Malformed binary cache entry.");
                try
                {
                    if (Unchanged(LocalFile(file.Path), file)) valid.Add(file);
                    else rejected.Add($"{file.Path}: image changed.");
                }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException)
                {
                    rejected.Add($"{file.Path}: {exception.Message}");
                }
            }
            state = Build(document with { Files = [.. valid] }, true,
                rejected.Count == 0 ? null : $"{rejected.Count} cached binaries invalidated. " + string.Join("\n", rejected.Take(10)))
                with
            { Invalidated = rejected.Count };
        }
        catch (Exception exception) when (exception is FileNotFoundException or DirectoryNotFoundException)
        {
            state = new(null, new Dictionary<string, PoolTagBinaryMatch[]>(), null);
        }
        catch (Exception exception) when (exception is IOException or InvalidDataException or UnauthorizedAccessException or JsonException or ArgumentException)
        {
            state = new(null, new Dictionary<string, PoolTagBinaryMatch[]>(), $"Binary scan cache unavailable: {exception.Message}");
        }
    }

    private static FileInfo LocalFile(string path)
    {
        var attributes = File.GetAttributes(path);
        if ((attributes & NotLocal) != 0) throw new IOException("Offline file skipped; hydration is disabled.");
        var info = new FileInfo(path);
        if (!info.Exists) throw new FileNotFoundException("Binary no longer exists.", path);
        return info;
    }

    private static bool Unchanged(FileInfo info, PoolTagBinaryFile file) =>
        info.Length == file.Length && info.LastWriteTimeUtc.Ticks == file.LastWriteUtcTicks;

    private static State Build(PoolTagBinaryCache document, bool cached, string? problem, IReadOnlySet<string>? reused = null)
    {
        var matches = new Dictionary<string, List<PoolTagBinaryMatch>>(StringComparer.Ordinal);
        foreach (var file in document.Files)
            foreach (var tag in file.Tags.Distinct(StringComparer.Ordinal))
            {
                if (!matches.TryGetValue(tag, out var list)) matches[tag] = list = [];
                list.Add(new(file.Path, file.Sha256, cached || reused?.Contains(file.Path) == true));
            }
        return new(document, matches.ToDictionary(pair => pair.Key,
            pair => pair.Value.DistinctBy(match => match.Path, StringComparer.OrdinalIgnoreCase)
                .OrderBy(match => match.Path, StringComparer.OrdinalIgnoreCase).ToArray(), StringComparer.Ordinal), problem);
    }

    private void Save(PoolTagBinaryCache document, CancellationToken cancellationToken)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(cachePath))!);
        var temporary = cachePath + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                JsonSerializer.Serialize(stream, document, PoolTagBinaryJsonContext.Default.PoolTagBinaryCache);
                if (stream.Length > MaximumCacheBytes) throw new IOException("Binary scan cache exceeds the supported size.");
                stream.Flush(flushToDisk: true);
            }
            cancellationToken.ThrowIfCancellationRequested();
            File.Move(temporary, cachePath, overwrite: true);
        }
        finally
        {
            if (File.Exists(temporary)) File.Delete(temporary);
        }
    }
}

[JsonSerializable(typeof(PoolTagBinaryCache))]
internal sealed partial class PoolTagBinaryJsonContext : JsonSerializerContext;
