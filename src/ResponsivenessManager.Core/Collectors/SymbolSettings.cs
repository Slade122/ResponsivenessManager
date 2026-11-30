namespace ResponsivenessManager.Core.Collectors;

public sealed record SymbolSettings
{
    public string CacheDirectory { get; init; } = TraceSymbolizer.CacheDirectory;
    public string[] LocalDirectories { get; init; } = [];
    public bool DownloadSymbols { get; init; }
    public bool MicrosoftServer { get; init; } = true;
    public string[] CustomServers { get; init; } = [];

    public static SymbolSettings Default()
    {
        var configured = Environment.GetEnvironmentVariable("_NT_SYMBOL_PATH") ?? "";
        var cache = configured.Split(';', StringSplitOptions.RemoveEmptyEntries)
            .SelectMany(part => part.Split('*', StringSplitOptions.RemoveEmptyEntries))
            .FirstOrDefault(part => Path.IsPathFullyQualified(part) && !part.StartsWith(@"\\", StringComparison.Ordinal));
        return new() { CacheDirectory = cache ?? TraceSymbolizer.CacheDirectory };
    }

    public string? Validate()
    {
        if (!ValidPath(CacheDirectory)) return "Enter an absolute cache folder without semicolons or asterisks.";
        if (LocalDirectories is null || LocalDirectories.Any(path => !ValidPath(path)))
            return "Each local symbol folder must be an absolute path without semicolons or asterisks.";
        if (CustomServers is null || CustomServers.Any(server => !ValidServer(server)))
            return "Each symbol server must be an HTTP or HTTPS URL without credentials, query, or fragment.";
        if (DownloadSymbols && !MicrosoftServer && CustomServers.Length == 0)
            return "Enable the Microsoft server or add a custom server to download symbols.";
        return null;
    }

    public string SymbolPath()
    {
        var error = Validate();
        if (error is not null) throw new ArgumentException(error);
        var paths = new List<string> { CacheDirectory };
        paths.AddRange(LocalDirectories);
        if (DownloadSymbols)
        {
            if (MicrosoftServer) paths.Add($"srv*{CacheDirectory}*https://msdl.microsoft.com/download/symbols");
            paths.AddRange(CustomServers.Select(server => $"srv*{CacheDirectory}*{server.TrimEnd('/')}"));
        }
        return string.Join(';', paths);
    }

    private static bool ValidPath(string? path) =>
        !string.IsNullOrWhiteSpace(path) && Path.IsPathFullyQualified(path) && path.IndexOfAny([';', '*', '\0']) < 0;

    private static bool ValidServer(string? server) =>
        !string.IsNullOrWhiteSpace(server) && !server.Contains(';') && !server.Contains('*') &&
        Uri.TryCreate(server, UriKind.Absolute, out var uri) && (uri.Scheme is "http" or "https") &&
        uri.Host.Length > 0 && uri.UserInfo.Length == 0 && uri.Query.Length == 0 && uri.Fragment.Length == 0;
}
