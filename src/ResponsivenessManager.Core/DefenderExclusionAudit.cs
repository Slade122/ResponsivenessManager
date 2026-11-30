namespace ResponsivenessManager.Core;

public static class DefenderExclusionAudit
{
    public static bool MatchesProcessExclusion(string executablePath, IEnumerable<string> processExclusions)
    {
        var executable = Normalize(executablePath);
        if (executable is null) return false;

        return processExclusions.Any(exclusion =>
        {
            var normalized = Normalize(Environment.ExpandEnvironmentVariables(exclusion));
            return string.Equals(normalized, executable, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(exclusion, Path.GetFileName(executable), StringComparison.OrdinalIgnoreCase);
        });
    }

    public static bool MatchesPathExclusion(string executablePath, IEnumerable<string> pathExclusions)
    {
        var executable = Normalize(executablePath);
        if (executable is null) return false;

        return pathExclusions.Any(exclusion =>
        {
            var normalized = Normalize(Environment.ExpandEnvironmentVariables(exclusion));
            return normalized is not null &&
                (string.Equals(normalized, executable, StringComparison.OrdinalIgnoreCase) ||
                 executable.StartsWith(normalized.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) +
                     Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase));
        });
    }

    private static string? Normalize(string path)
    {
        if (string.IsNullOrWhiteSpace(path) || path.IndexOfAny(['*', '?']) >= 0 || !Path.IsPathFullyQualified(path))
            return null;
        try { return Path.GetFullPath(path); }
        catch (Exception exception) when (exception is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return null;
        }
    }
}
