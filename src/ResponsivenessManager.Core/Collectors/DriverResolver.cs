using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;

namespace ResponsivenessManager.Core.Collectors;

public sealed record DriverInfo(string FileName, string Description)
{
    /// <summary>File version of the loaded image, with the vendor's marketing version where known (NVIDIA).</summary>
    public string? Version { get; init; }

    internal static string? FriendlyVersion(string fileName, string? fileVersion)
    {
        if (string.IsNullOrWhiteSpace(fileVersion)) return null;
        var version = fileVersion.Split(' ')[0].Trim();
        var parts = version.Split('.');
        if (fileName.Equals("nvlddmkm.sys", StringComparison.OrdinalIgnoreCase) && parts.Length == 4 &&
            int.TryParse(parts[2], out var build) && int.TryParse(parts[3], out var revision))
        {
            var digits = (build % 10 * 10000 + revision).ToString("00000");
            return $"{int.Parse(digits[..3])}.{digits[3..]} ({version})";
        }

        return version;
    }
}

public readonly record struct LoadedDriverImage(ulong Start, uint Size, string FileName, string KernelPath);
public sealed record LoadedDriverImages(IReadOnlyList<LoadedDriverImage> Images, string? Error);

/// <summary>
/// Resolves kernel code addresses (DPC/ISR routines) to the driver image that contains them, using
/// SystemModuleInformation. Real kernel addresses are only returned to elevated callers.
/// </summary>
public sealed unsafe class DriverResolver
{
    private const int ModuleEntrySize = 296;
    private static readonly DriverInfo Unknown = new("unknown", "Unknown driver");
    private readonly Dictionary<string, DriverInfo> descriptions = new(StringComparer.OrdinalIgnoreCase);
    private Module[] modules = [];
    private long loadedAt = long.MinValue;

    public int ModuleCount => modules.Length;

    public DriverInfo Resolve(ulong address)
    {
        var info = Find(address);
        if (info is null && IsReloadDue(Environment.TickCount64, loadedAt))
        {
            Reload();
            info = Find(address);
        }

        return info ?? Unknown;
    }

    internal static bool IsReloadDue(long now, long lastLoaded) =>
        lastLoaded == long.MinValue || now - lastLoaded > 10_000;

    public void Reload()
    {
        loadedAt = Environment.TickCount64;
        var result = GetLoadedImages();
        if (result.Error is not null) return;
        modules = [.. result.Images.Where(image => image.Start != 0 && image.Size != 0)
            .Select(image => new Module(image.Start, image.Start + image.Size, Describe(image.FileName, image.KernelPath)))
            .OrderBy(module => module.Start)];
    }

    public static LoadedDriverImages GetLoadedImages()
    {
        const uint maximumCapacity = 16 * 1024 * 1024;
        uint capacity = 256 * 1024;
        while (true)
        {
            var buffer = NativeMemory.Alloc(capacity);
            try
            {
                var status = NativeMethods.NtQuerySystemInformation(NativeMethods.SystemModuleInformation, buffer, capacity, out var needed);
                if (status == NativeMethods.StatusInfoLengthMismatch)
                {
                    if (capacity >= maximumCapacity || needed > maximumCapacity)
                        return new([], "Windows loaded-image list exceeds the supported buffer size.");
                    capacity = (uint)Math.Min(maximumCapacity, Math.Max((long)capacity * 2, (long)needed + 4096));
                    continue;
                }

                if (status != 0)
                {
                    return new([], $"Windows refused the loaded-image query (0x{status:X8}).");
                }

                var count = *(uint*)buffer;
                if (count > (capacity - 8) / ModuleEntrySize)
                    return new([], "Windows returned an invalid loaded-image list.");
                var list = new List<LoadedDriverImage>((int)count);
                for (var index = 0; index < count; index++)
                {
                    var entry = (byte*)buffer + 8 + index * ModuleEntrySize;
                    var imageBase = *(ulong*)(entry + 16);
                    var imageSize = *(uint*)(entry + 24);
                    var fileNameOffset = *(ushort*)(entry + 38);
                    var path = Encoding.ASCII.GetString(entry + 40, StrLength(entry + 40, 256));
                    var fileName = fileNameOffset < path.Length ? path[fileNameOffset..] : Path.GetFileName(path);
                    list.Add(new(imageBase, imageSize, fileName, path));
                }

                return new(list, null);
            }
            finally
            {
                NativeMemory.Free(buffer);
            }
        }
    }

    private DriverInfo? Find(ulong address)
    {
        var snapshot = modules;
        int low = 0, high = snapshot.Length - 1;
        while (low <= high)
        {
            var middle = (low + high) >>> 1;
            var module = snapshot[middle];
            if (address < module.Start)
            {
                high = middle - 1;
            }
            else if (address >= module.End)
            {
                low = middle + 1;
            }
            else
            {
                return module.Info;
            }
        }

        return null;
    }

    private DriverInfo Describe(string fileName, string kernelPath)
    {
        if (descriptions.TryGetValue(kernelPath, out var cached))
        {
            return cached;
        }

        var description = fileName.ToLowerInvariant() switch
        {
            "ntoskrnl.exe" => "Windows kernel (timers, scheduler)",
            "hal.dll" => "Hardware abstraction layer",
            _ => null,
        };

        string? version = null;
        try
        {
            var path = ToWin32Path(kernelPath);
            if (path is not null && File.Exists(path))
            {
                var info = FileVersionInfo.GetVersionInfo(path);
                description ??= info.FileDescription?.Trim();
                version = DriverInfo.FriendlyVersion(fileName, info.FileVersion);
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException)
        {
        }

        var result = new DriverInfo(fileName, string.IsNullOrWhiteSpace(description) ? fileName : description) { Version = version };
        descriptions[kernelPath] = result;
        return result;
    }

    internal static string? ToWin32Path(string kernelPath)
    {
        var windows = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        if (kernelPath.StartsWith(@"\SystemRoot\", StringComparison.OrdinalIgnoreCase))
        {
            return Path.Combine(windows, kernelPath[@"\SystemRoot\".Length..]);
        }

        if (kernelPath.StartsWith(@"\??\", StringComparison.Ordinal))
        {
            return kernelPath[4..];
        }

        if (kernelPath.StartsWith(@"\Windows\", StringComparison.OrdinalIgnoreCase))
        {
            return Path.Combine(windows, kernelPath[@"\Windows\".Length..]);
        }

        if (kernelPath.StartsWith(@"System32\", StringComparison.OrdinalIgnoreCase))
        {
            return Path.Combine(windows, kernelPath);
        }

        return Path.IsPathFullyQualified(kernelPath) ? kernelPath : null;
    }

    private static int StrLength(byte* text, int maximum)
    {
        var length = 0;
        while (length < maximum && text[length] != 0)
        {
            length++;
        }

        return length;
    }

    private readonly record struct Module(ulong Start, ulong End, DriverInfo Info);
}
