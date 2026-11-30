using System.Diagnostics;
using System.Text;
using System.Management;
using System.Runtime.InteropServices;

namespace ResponsivenessManager.Services;

internal sealed record DefenderExclusionSnapshot(
    bool? AntivirusEnabled,
    bool? RealTimeProtectionEnabled,
    IReadOnlyList<string> Paths,
    IReadOnlyList<string> Processes,
    IReadOnlyList<string> Extensions)
{
    public string? StatusError { get; init; }
    public string? PreferenceError { get; init; }
    public string? Mode { get; init; }
    public string? SignatureVersion { get; init; }
}

internal static class DefenderExclusionService
{
    private static readonly string PowerShellPath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.System), @"WindowsPowerShell\v1.0\powershell.exe");

    public static Task<DefenderExclusionSnapshot> ReadAsync() => Task.Run(() =>
    {
        bool? antivirus = null, realtime = null;
        string? statusError = null, preferenceError = null, mode = null, signature = null;
        IReadOnlyList<string> paths = [], processes = [], extensions = [];
        Read("MSFT_MpComputerStatus", item =>
        {
            antivirus = Value(item, "AntivirusEnabled") as bool?;
            realtime = Value(item, "RealTimeProtectionEnabled") as bool?;
            mode = Value(item, "AMRunningMode") as string;
            signature = Value(item, "AntivirusSignatureVersion") as string;
        }, out statusError);
        Read("MSFT_MpPreference", item =>
        {
            paths = Strings(Value(item, "ExclusionPath"));
            processes = Strings(Value(item, "ExclusionProcess"));
            extensions = Strings(Value(item, "ExclusionExtension"));
        }, out preferenceError);
        return new DefenderExclusionSnapshot(antivirus, realtime, paths, processes, extensions)
        {
            StatusError = statusError, PreferenceError = preferenceError, Mode = mode, SignatureVersion = signature,
        };
    });

    private static void Read(string className, Action<ManagementObject> read, out string? error)
    {
        error = null;
        try
        {
            using var search = new ManagementObjectSearcher(new ManagementScope(@"root\Microsoft\Windows\Defender"),
                new ObjectQuery($"SELECT * FROM {className}"),
                new System.Management.EnumerationOptions { Timeout = TimeSpan.FromSeconds(5), ReturnImmediately = false });
            using var results = search.Get();
            foreach (ManagementObject item in results)
            {
                using (item) read(item);
                return;
            }
            error = "Defender provider returned no settings.";
        }
        catch (Exception exception) when (exception is ManagementException or COMException or UnauthorizedAccessException)
        {
            error = exception.Message;
        }
    }

    private static object? Value(ManagementObject item, string name) =>
        item.Properties.Cast<PropertyData>().FirstOrDefault(property => property.Name.Equals(name, StringComparison.OrdinalIgnoreCase))?.Value;

    private static IReadOnlyList<string> Strings(object? value) => value switch
    {
        null => [],
        string[] values => values.Where(text => !string.IsNullOrWhiteSpace(text)).ToArray(),
        _ => throw new ManagementException("Defender returned an unexpected exclusion value."),
    };

    public static Task AddAsync(string parameter, string value) => RunMutationAsync(parameter, value, add: true);

    public static Task RemoveAsync(string parameter, string value) => RunMutationAsync(parameter, value, add: false);

    private static Task RunMutationAsync(string parameter, string value, bool add) => Task.Run(() =>
    {
        if (parameter is not ("ExclusionPath" or "ExclusionProcess" or "ExclusionExtension"))
            throw new ArgumentOutOfRangeException(nameof(parameter));

        var encodedValue = Convert.ToBase64String(Encoding.UTF8.GetBytes(value));
        var operation = add ? "Add-MpPreference" : "Remove-MpPreference";
        var script = $"""
            $ErrorActionPreference = 'Stop'
            $value = [Text.Encoding]::UTF8.GetString([Convert]::FromBase64String('{encodedValue}'))
            {operation} -{parameter} $value -ErrorAction Stop
            """;
        Run(script);
    });

    private static string Run(string script)
    {
        var start = new ProcessStartInfo(PowerShellPath)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        start.ArgumentList.Add("-NoProfile");
        start.ArgumentList.Add("-NonInteractive");
        start.ArgumentList.Add("-EncodedCommand");
        start.ArgumentList.Add(Convert.ToBase64String(Encoding.Unicode.GetBytes(script)));

        using var process = Process.Start(start) ?? throw new InvalidOperationException("Could not start Windows PowerShell.");
        var outputTask = process.StandardOutput.ReadToEndAsync();
        var errorTask = process.StandardError.ReadToEndAsync();
        if (!process.WaitForExit(15000))
        {
            process.Kill(entireProcessTree: true);
            process.WaitForExit();
            throw new InvalidOperationException("Windows Defender command timed out.");
        }
        var output = outputTask.GetAwaiter().GetResult();
        var error = errorTask.GetAwaiter().GetResult();
        if (process.ExitCode != 0)
            throw new InvalidOperationException(string.IsNullOrWhiteSpace(error) ? "Windows Defender command failed." : error.Trim());
        return output;
    }

}
