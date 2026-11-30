using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using ResponsivenessManager.Core.Collectors;
using ResponsivenessManager.Core.Analysis;

namespace ResponsivenessManager.Core.ResourceMonitor;

public sealed record LoadedDriverRecord(string FileName, string KernelPath, string? Path, uint ImageBytes,
    string? Description, string? Company, string? Version, string? MetadataStatus);

public sealed record LoadedFilterRecord(FilterStackEntry Filter, string? DriverPath, string? MappingStatus);

public sealed record DriverInventorySnapshot(long Milliseconds, DateTime Time, IReadOnlyList<LoadedDriverRecord> Drivers,
    IReadOnlyList<LoadedFilterRecord> Filters, string? DriverError, string? FilterError)
{
    public static readonly DriverInventorySnapshot Empty = new(0, default, [], [], "Reading loaded drivers.", "Reading loaded filters.");
}

public sealed class DriverInventoryCollector
{
    private readonly Dictionary<string, (long Length, DateTime Written, string? Description, string? Company, string? Version)> metadata =
        new(StringComparer.OrdinalIgnoreCase);

    public DriverInventorySnapshot Read()
    {
        var images = DriverResolver.GetLoadedImages();
        var drivers = images.Images.Select(ReadDriver).OrderBy(row => row.FileName, StringComparer.OrdinalIgnoreCase).ToArray();
        IReadOnlyList<LoadedFilterRecord> filters = [];
        string? filterError = null;
        try
        {
            filters = FilterStackReader.Read().Select(filter =>
            {
                var (path, error) = ServiceCollector.ReadImagePath(filter.Name);
                return new LoadedFilterRecord(filter, NormalizePath(path), error);
            }).ToArray();
        }
        catch (Exception exception) when (exception is COMException or IOException or UnauthorizedAccessException or Win32Exception)
        {
            filterError = $"Filter inventory unavailable: {exception.Message}";
        }
        var livePaths = drivers.Select(row => row.Path).OfType<string>().ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var path in metadata.Keys.Where(path => !livePaths.Contains(path)).ToArray()) metadata.Remove(path);
        return new(Environment.TickCount64, DateTime.Now, drivers, filters, images.Error, filterError);
    }

    private LoadedDriverRecord ReadDriver(LoadedDriverImage image)
    {
        var path = NormalizePath(image.KernelPath);
        LoadedDriverRecord Missing(string status) => new(image.FileName, image.KernelPath, path, image.Size, null, null, null, status);
        if (path is null) return Missing("Windows path could not be resolved.");
        if (path.StartsWith(@"\\", StringComparison.Ordinal)) return Missing("Remote image metadata was not read.");
        try
        {
            var file = new FileInfo(path);
            if (!file.Exists) return Missing("Image file is no longer available.");
            if (!CanReadMetadata(file.Attributes)) return Missing("File is offline, recalled on access or a reparse point; metadata was not read.");
            if (!metadata.TryGetValue(path, out var cached) || cached.Length != file.Length || cached.Written != file.LastWriteTimeUtc)
            {
                var version = FileVersionInfo.GetVersionInfo(path);
                cached = (file.Length, file.LastWriteTimeUtc, Clean(version.FileDescription), Clean(version.CompanyName), Clean(version.FileVersion));
                metadata[path] = cached;
            }
            return new(image.FileName, image.KernelPath, path, image.Size, cached.Description, cached.Company, cached.Version, null);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException or Win32Exception)
        {
            return Missing($"File metadata unavailable: {exception.Message}");
        }
    }

    internal static bool CanReadMetadata(FileAttributes attributes) => ((int)attributes & 0x441400) == 0;
    private static string? Clean(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    internal static string? NormalizePath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return null;
        path = Environment.ExpandEnvironmentVariables(path.Trim().Trim('"'));
        var resolved = DriverResolver.ToWin32Path(path);
        return resolved is not null && Path.IsPathFullyQualified(resolved) &&
            !resolved.StartsWith(@"\Device\", StringComparison.OrdinalIgnoreCase) ? resolved : null;
    }
}

public sealed record FilterUsageRow(string Name, string? Altitude, int? Instances, int? Frame,
    LoadedDriverRecord? Driver, FilterRow? Activity, bool? Observed, string? Status);

public static class DriverInventoryProjection
{
    public static IReadOnlyList<FilterUsageRow> Filters(DriverInventorySnapshot inventory, IReadOnlyList<FilterRow> activity, bool timingAvailable)
    {
        var paths = inventory.Drivers.Where(row => row.Path is not null)
            .GroupBy(row => row.Path!, StringComparer.OrdinalIgnoreCase).ToDictionary(group => group.Key, group => group.ToArray(), StringComparer.OrdinalIgnoreCase);
        var images = inventory.Drivers.GroupBy(row => row.FileName, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(group => group.Key, group => group.Count(), StringComparer.OrdinalIgnoreCase);
        var filterPaths = inventory.Filters.Where(row => row.DriverPath is not null).GroupBy(row => row.DriverPath!, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(group => group.Key, group => group.Count(), StringComparer.OrdinalIgnoreCase);
        var observed = activity.GroupBy(row => row.FileName, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(group => group.Key, group => group.ToArray(), StringComparer.OrdinalIgnoreCase);
        var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var rows = new List<FilterUsageRow>();
        foreach (var entry in inventory.Filters)
        {
            var matches = entry.DriverPath is not null ? paths.GetValueOrDefault(entry.DriverPath) : null;
            var driver = matches is { Length: 1 } ? matches[0] : null;
            var canMatch = driver is not null && images[driver.FileName] == 1 && filterPaths[entry.DriverPath!] == 1;
            var events = canMatch ? observed.GetValueOrDefault(driver!.FileName) : null;
            if (events is { Length: > 1 }) canMatch = false;
            var measured = timingAvailable && canMatch && events is { Length: 1 } ? events[0] : null;
            if (canMatch && events is { Length: 1 }) used.Add(driver!.FileName);
            rows.Add(new(entry.Filter.Name, entry.Filter.Altitude, entry.Filter.Instances, entry.Filter.Frame, driver, measured,
                timingAvailable && canMatch ? measured is not null : null,
                entry.MappingStatus ?? (!canMatch ? "Activity mapping is unverified or ambiguous." : null)));
        }
        if (timingAvailable)
        {
            foreach (var group in observed.Values.Where(group => !used.Contains(group[0].FileName)))
            {
                var row = group[0];
                rows.Add(new(row.FileName, null, null, null, null, group.Length == 1 ? row : null, group.Length == 1 ? true : null,
                    group.Length == 1 ? "Observed activity; no unique loaded-filter mapping." : "Activity identity is ambiguous; timing withheld."));
            }
        }
        return rows.OrderByDescending(row => row.Activity?.SlowPerSecond ?? -1)
            .ThenByDescending(row => row.Activity?.LongestMs ?? -1).ThenBy(row => row.Name, StringComparer.OrdinalIgnoreCase).ToArray();
    }
}
