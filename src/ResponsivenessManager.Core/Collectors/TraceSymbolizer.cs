using System.Globalization;
using Microsoft.Diagnostics.Symbols;

namespace ResponsivenessManager.Core.Collectors;

/// <summary>Identifies the exact PDB associated with a binary.</summary>
internal sealed record TracePdb(string PdbName, Guid Guid, int Age);

internal static class TraceSymbolizer
{
    public static string CacheDirectory { get; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "ResponsivenessManager", "Symbols");

    internal static string? FindCachedSymbol(TracePdb pdb, string symbolPath, TextWriter log)
    {
        var name = Path.GetFileName(pdb.PdbName);
        if (string.IsNullOrEmpty(name) || name is "." or "..") return null;
        var key = pdb.Guid.ToString("N").ToUpperInvariant() + pdb.Age.ToString("X", CultureInfo.InvariantCulture);
        foreach (var root in symbolPath.Split([';', '*'], StringSplitOptions.RemoveEmptyEntries))
        {
            if (!Path.IsPathFullyQualified(root)) continue;
            var directory = Path.Combine(root, name, key);
            if (!File.Exists(Path.Combine(directory, name))) continue;
            using var localReader = new SymbolReader(log, directory) { SecurityCheck = _ => true };
            if (localReader.FindSymbolFilePath(name, pdb.Guid, pdb.Age) is { } path) return path;
        }
        return null;
    }
}
