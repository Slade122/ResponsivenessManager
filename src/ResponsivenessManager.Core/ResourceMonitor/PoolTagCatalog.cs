using System.Collections.Concurrent;
using System.IO.Enumeration;
using System.Runtime.InteropServices;
using System.Security;

namespace ResponsivenessManager.Core.ResourceMonitor;

public sealed record PoolTagDefinition(string Binary, string Purpose, string Details, bool IsPattern, bool IsAmbiguous);

public sealed class PoolTagCatalog
{
    private const int MaximumCachedTags = 8192;
    private sealed record Entry(string Tag, string Binary, string Purpose)
    {
        public bool IsPattern => Tag.Contains('*') || Tag.Contains('?');
        public int Specificity => Tag.Count(character => character is not '*' and not '?') * 8 - Tag.Count(character => character == '*');
    }

    private static readonly Lazy<PoolTagCatalog> Installed = new(LoadInstalled);
    private static readonly PoolTagDefinition Unknown = new("Unknown", "Not documented",
        "No definition was found in the tag catalog. Pool tags are not unique driver identities.", false, false);
    private readonly Dictionary<string, List<Entry>> exact = new(StringComparer.Ordinal);
    private readonly List<Entry> patterns = [];
    private readonly ConcurrentDictionary<string, PoolTagDefinition> resolved = new(StringComparer.Ordinal);

    private PoolTagCatalog(string? source, string? problem)
    {
        Source = source;
        Problem = problem;
    }

    public static PoolTagCatalog Default => Installed.Value;
    public string? Source { get; }
    public string? Problem { get; private set; }

    public PoolTagDefinition Find(string tag)
    {
        if (resolved.TryGetValue(tag, out var definition)) return definition;
        definition = Resolve(tag);
        if (resolved.Count < MaximumCachedTags) resolved.TryAdd(tag, definition);
        return definition;
    }

    public static PoolTagCatalog Parse(IEnumerable<string> lines, string source)
    {
        var catalog = new PoolTagCatalog(source, null);
        var invalid = 0;
        foreach (var line in lines)
        {
            var text = line.TrimStart();
            if (string.IsNullOrWhiteSpace(text) || text.StartsWith("//", StringComparison.Ordinal) ||
                text.StartsWith('#') || text.StartsWith(';') ||
                text.Equals("rem", StringComparison.OrdinalIgnoreCase) ||
                (text.Length > 3 && text.StartsWith("rem", StringComparison.OrdinalIgnoreCase) && char.IsWhiteSpace(text[3])))
                continue;
            // Some SDK entries omit the space after the four-byte tag.
            var split = line.Length > 5 && line[4] == '-' && char.IsWhiteSpace(line[5])
                ? (Left: line[..4].TrimEnd(), Right: line[5..].TrimStart()) : SplitField(line);
            if (split is not { } fields) continue;
            if (fields.Left.Length is < 1 or > 4)
            {
                invalid++;
                continue;
            }
            var definition = SplitField(fields.Right);
            var binary = definition?.Left.Trim() ?? "Unknown";
            if (binary.Length == 0 || binary.Equals("<unknown>", StringComparison.OrdinalIgnoreCase))
                binary = "Unknown";
            var purpose = (definition?.Right ?? fields.Right).Trim();
            var entry = new Entry(fields.Left, binary, purpose.Length == 0 ? "Not documented" : purpose);
            if (entry.IsPattern)
                catalog.patterns.Add(entry);
            else
            {
                if (!catalog.exact.TryGetValue(entry.Tag, out var entries))
                    catalog.exact[entry.Tag] = entries = [];
                entries.Add(entry);
            }
        }
        if (catalog.exact.Count == 0 && catalog.patterns.Count == 0)
            catalog.Problem = $"Tag definitions unavailable: {source} contains no valid entries.";
        else if (invalid > 0)
            catalog.Problem = $"Tag catalog is incomplete: {invalid:N0} line{(invalid == 1 ? "" : "s")} could not be parsed in {source}.";
        return catalog;
    }

    public static PoolTagCatalog Load(IEnumerable<string> paths)
    {
        foreach (var path in paths)
        {
            if (!File.Exists(path)) continue;
            try
            {
                return Parse(File.ReadLines(path), path);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or SecurityException)
            {
                return new(path, $"Tag definitions unavailable: {exception.Message}");
            }
        }
        return new(null, "Tag definitions unavailable. Install Debugging Tools for Windows, or provide pooltag.txt beside the app.");
    }

    private PoolTagDefinition Resolve(string tag)
    {
        if (exact.TryGetValue(tag, out var entries)) return Describe(entries);
        var matches = patterns.Where(entry => FileSystemName.MatchesSimpleExpression(
            entry.Tag.Contains('*') ? entry.Tag : entry.Tag.PadRight(4), tag.PadRight(4), ignoreCase: false)).ToArray();
        if (matches.Length == 0) return Unknown;
        var specificity = matches.Max(entry => entry.Specificity);
        return Describe(matches.Where(entry => entry.Specificity == specificity));
    }

    private PoolTagDefinition Describe(IEnumerable<Entry> matches)
    {
        var entries = matches.Distinct().ToArray();
        var binary = string.Join("; ", entries.Select(entry => entry.Binary).Distinct(StringComparer.OrdinalIgnoreCase));
        var purpose = entries.Length == 1 ? entries[0].Purpose :
            string.Join("; ", entries.Select(entry => $"{entry.Binary}: {entry.Purpose}"));
        var pattern = entries.Any(entry => entry.IsPattern);
        var details = $"Catalog: {Source}\n" +
            string.Join("\n", entries.Select(entry => $"{entry.Tag}: {entry.Binary} / {entry.Purpose}")) +
            (pattern ? "\nWildcard catalog match; this is a general allocation category." : "\nExact catalog tag match.") +
            (entries.Length > 1 ? "\nMultiple catalog mappings are possible." : "") +
            "\nTags can be reused. This is documented attribution, not a traced allocation owner or call stack.";
        return new(binary, purpose, details, pattern, entries.Length > 1);
    }

    private static (string Left, string Right)? SplitField(string value)
    {
        for (var index = 1; index < value.Length - 1; index++)
        {
            if (value[index] == '-' && char.IsWhiteSpace(value[index - 1]) && char.IsWhiteSpace(value[index + 1]))
                return (value[..index].TrimEnd(), value[(index + 1)..].TrimStart());
        }
        return null;
    }

    private static PoolTagCatalog LoadInstalled()
    {
        var paths = new List<string> { Path.Combine(AppContext.BaseDirectory, "pooltag.txt") };
        var architecture = RuntimeInformation.ProcessArchitecture.ToString().ToLowerInvariant();
        foreach (var root in new[] { Environment.SpecialFolder.ProgramFilesX86, Environment.SpecialFolder.ProgramFiles })
        {
            var programFiles = Environment.GetFolderPath(root);
            if (programFiles.Length == 0) continue;
            foreach (var platform in new[] { architecture, "x64", "x86", "arm64" }.Distinct())
            {
                paths.Add(Path.Combine(programFiles, "Windows Kits", "10", "Debuggers", platform, "triage", "pooltag.txt"));
                paths.Add(Path.Combine(programFiles, "Windows Kits", "10", "Tools", platform, "pooltag.txt"));
                var legacyPlatform = platform switch { "x64" => "amd64", "x86" => "i386", _ => platform };
                paths.Add(Path.Combine(programFiles, "Windows Kits", "10", "Tools", "Other", legacyPlatform, "pooltag.txt"));
                paths.Add(Path.Combine(programFiles, "Windows Kits", "10", "Tools", "Other", legacyPlatform, "poolmon", "pooltag.txt"));
            }
        }
        return Load(paths);
    }
}
