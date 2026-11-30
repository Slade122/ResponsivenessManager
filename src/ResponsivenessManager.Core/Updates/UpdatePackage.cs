using System.IO.Compression;

namespace ResponsivenessManager.Core.Updates;

public static class UpdatePackage
{
    public const string ExecutableName = "ResponsivenessManager.exe";

    /// <summary>Never install over a developer checkout, its ancestors, or a build output beneath one.</summary>
    public static void ValidateInstallDirectory(string directory)
    {
        var root = new DirectoryInfo(Path.GetFullPath(directory));
        if (!root.Exists || root.Parent is null) throw new IOException("The installation directory is unavailable.");
        for (var current = root; current is not null; current = current.Parent)
        {
            if (File.Exists(Path.Combine(current.FullName, ".git")) || Directory.Exists(Path.Combine(current.FullName, ".git")) ||
                current.EnumerateFiles("*.sln*").Any() || current.EnumerateFiles("*.*proj").Any())
                throw new IOException("Automatic installation is disabled in source checkouts and build trees. Use a separate published installation.");
            if ((current.Attributes & FileAttributes.ReparsePoint) != 0)
                throw new IOException("Automatic installation cannot target a linked directory.");
        }
        if (!File.Exists(Path.Combine(root.FullName, ExecutableName)))
            throw new IOException("The published application executable was not found.");
    }

    internal static string SafeRelativePath(string name)
    {
        var normalized = name.Replace('\\', '/');
        var parts = normalized.TrimEnd('/').Split('/');
        if (string.IsNullOrEmpty(normalized) || normalized.StartsWith('/') || parts.Any(part =>
            string.IsNullOrWhiteSpace(part) || part is "." or ".." || part.EndsWith('.') || part.EndsWith(' ') ||
            part.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 ||
            IsDeviceName(part)))
            throw new InvalidDataException($"Unsafe update archive path: {name}");
        if (parts.Any(part => part.Equals(".git", StringComparison.OrdinalIgnoreCase) ||
                              part.Equals("settings.json", StringComparison.OrdinalIgnoreCase) ||
                              part.Equals("Recordings", StringComparison.OrdinalIgnoreCase) ||
                              part.Equals("Symbols", StringComparison.OrdinalIgnoreCase) ||
                              part.Equals("crash.log", StringComparison.OrdinalIgnoreCase)))
            throw new InvalidDataException("The update archive attempts to replace user data or source control files.");
        return Path.Combine(parts);
    }

    private static bool IsDeviceName(string part)
    {
        var stem = part.Split('.')[0];
        return stem.Equals("CON", StringComparison.OrdinalIgnoreCase) || stem.Equals("PRN", StringComparison.OrdinalIgnoreCase) ||
               stem.Equals("AUX", StringComparison.OrdinalIgnoreCase) || stem.Equals("NUL", StringComparison.OrdinalIgnoreCase) ||
               stem.Length == 4 && (stem.StartsWith("COM", StringComparison.OrdinalIgnoreCase) || stem.StartsWith("LPT", StringComparison.OrdinalIgnoreCase)) &&
               "123456789¹²³".Contains(stem[3]);
    }

    public static void Extract(string archive, string destination, CancellationToken cancellationToken)
    {
        if (Directory.Exists(destination)) throw new IOException("Update extraction requires a new staging directory.");
        Directory.CreateDirectory(destination);
        try
        {
            using var zip = ZipFile.OpenRead(archive);
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            long expanded = 0;
            if (zip.Entries.Count > 25000) throw new InvalidDataException("Too many files in the update archive.");
            foreach (var entry in zip.Entries)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var relative = SafeRelativePath(entry.FullName);
                if (!seen.Add(relative)) throw new InvalidDataException("Duplicate paths in the update archive.");
                var attributes = entry.ExternalAttributes;
                if (((attributes >> 16) & 0xF000) == 0xA000 || (attributes & (int)FileAttributes.ReparsePoint) != 0)
                    throw new InvalidDataException("Links are not allowed in update archives.");
                expanded = checked(expanded + entry.Length);
                if (expanded > 4L * 1024 * 1024 * 1024) throw new InvalidDataException("The expanded update is too large.");
                var path = Path.Combine(destination, relative);
                if (entry.FullName.EndsWith('/') || entry.FullName.EndsWith('\\')) Directory.CreateDirectory(path);
                else
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                    using var input = entry.Open();
                    using var output = new FileStream(path, FileMode.CreateNew);
                    var buffer = new byte[81920];
                    int count;
                    long written = 0;
                    while ((count = input.Read(buffer)) > 0)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        written += count;
                        if (written > entry.Length) throw new InvalidDataException("Invalid expanded file size.");
                        output.Write(buffer, 0, count);
                    }
                    if (written != entry.Length) throw new InvalidDataException("Truncated update archive.");
                }
            }
            foreach (var required in new[] { ExecutableName, "FrameOverlay.exe", "ResponsivenessManager.dll", "ResponsivenessManager.Core.dll",
                         "ResponsivenessManager.runtimeconfig.json", "ResponsivenessManager.deps.json", "ResponsivenessManager.pri", "Assets/AppIcon.ico",
                         "ResponsivenessManager.FanWorker.exe", "ResponsivenessManager.FanWorker.dll",
                         "ResponsivenessManager.FanWorker.runtimeconfig.json", "ResponsivenessManager.FanWorker.deps.json",
                         "ResponsivenessManager.StartupWorker.exe", "ResponsivenessManager.StartupWorker.dll",
                         "ResponsivenessManager.StartupWorker.runtimeconfig.json", "ResponsivenessManager.StartupWorker.deps.json" })
                if (!File.Exists(Path.Combine(destination, required)))
                    throw new InvalidDataException($"The update is missing {required} in the published ZIP layout.");
        }
        catch
        {
            Directory.Delete(destination, true);
            throw;
        }
    }
}
