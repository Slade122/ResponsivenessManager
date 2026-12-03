using System.Text.Json;
using System.Text.Json.Serialization;
using ResponsivenessManager.Core.Collectors;

namespace ResponsivenessManager.Services;

public sealed class AppSettings
{
    private static readonly string FilePath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "ResponsivenessManager", "settings.json");

    public int? X { get; set; }

    public int? Y { get; set; }

    public int? Width { get; set; }

    public int? Height { get; set; }

    public bool Maximized { get; set; }

    public int Tab { get; set; }

    public int MonitorPage { get; set; }
    public int StartupView { get; set; }
    public int StartupResultsView { get; set; } = 5;

    public string CpuGrouping { get; set; } = "Hardware";
    /// <summary>App-wide CPU measurement: Time (busy), Utility (Windows % Processor Utility) or Etw (scheduler running time).</summary>
    public string CpuMeasurement { get; set; } = "Utility";

    public int SampleIntervalMilliseconds { get; set; } = 1000;

    public bool CpuUserKernelOverlay { get; set; } = true;
    public bool? CpuShowUser { get; set; }
    public bool? CpuShowKernel { get; set; }
    public bool? CpuShowCombined { get; set; }

    public bool CpuTopProcesses { get; set; } = true;

    public string SortColumn { get; set; } = "Cpu";

    public bool SortDescending { get; set; } = true;

    public bool ShowAllProcesses { get; set; }

    public bool ShowResources { get; set; } = true;

    public int OverviewHistoryMinutes { get; set; } = 1;

    private int memoryHistoryMinutes = 1;
    public int MemoryHistoryMinutes
    {
        get => memoryHistoryMinutes;
        set => memoryHistoryMinutes = value is 5 or 15 ? value : 1;
    }

    private int gpuHistoryMinutes = 1;
    public int GpuHistoryMinutes
    {
        get => gpuHistoryMinutes;
        set => gpuHistoryMinutes = value is 5 or 15 ? value : 1;
    }

    private int storageHistoryMinutes = 1;
    public int StorageHistoryMinutes
    {
        get => storageHistoryMinutes;
        set => storageHistoryMinutes = value is 5 or 15 ? value : 1;
    }

    private int networkHistoryMinutes = 1;
    private int driverHistoryMinutes = 1;
    public int DriverHistoryMinutes
    {
        get => driverHistoryMinutes;
        set => driverHistoryMinutes = value is 5 or 15 ? value : 1;
    }

    public int NetworkHistoryMinutes
    {
        get => networkHistoryMinutes;
        set => networkHistoryMinutes = value is 5 or 15 ? value : 1;
    }

    public bool AlwaysOnTop { get; set; }

    public string? OverlayPath { get; set; }

    public bool StartOverlay { get; set; }

    public bool FanControlEnabled { get; set; }

    public bool LedControlEnabled { get; set; } = true;

    public bool DefenderPageEnabled { get; set; } = true;

    public bool StartupTracingEnabled { get; set; } = true;

    public bool ShowExperimentalPages { get; set; }

    public bool VerdictEnabled { get; set; } = true;

    public string Theme { get; set; } = "Dark";
    public string AccentColor { get; set; } = ThemePalette.DefaultAccentHex;
    public string HeatPalette { get; set; } = "Default";
    public string TextSize { get; set; } = "Normal";
    public string RowDensity { get; set; } = "Normal";
    public string Backdrop { get; set; } = "None";
    public int DefaultGraphHistoryMinutes { get; set; } = 1;
    public static bool TryImportJson(string json, out AppSettings? settings, out string? error)
    {
        try
        {
            settings = JsonSerializer.Deserialize(json, SettingsJsonContext.Default.AppSettings);
            if (settings is null) throw new JsonException("Settings file is empty.");
            if (settings.Symbols?.Validate() is { } symbolError) throw new JsonException(symbolError);
            if (settings.Theme is not ("Dark" or "Light" or "Windows") ||
                settings.HeatPalette is not ("Default" or "Colorblind-safe" or "High contrast") ||
                settings.TextSize is not ("Small" or "Normal" or "Large") ||
                settings.RowDensity is not ("Compact" or "Normal" or "Comfortable") ||
                settings.Backdrop is not ("None" or "Mica" or "Mica Alt" or "Acrylic") ||
                settings.CpuMeasurement is not ("Time" or "Utility" or "Capacity" or "Etw") ||
                settings.SampleIntervalMilliseconds is not (250 or 500 or 1000 or 2000) ||
                settings.DefaultGraphHistoryMinutes is not (1 or 5 or 15) ||
                settings.AccentColor is null || settings.AccentColor != "Windows" && !System.Text.RegularExpressions.Regex.IsMatch(settings.AccentColor, "^#[0-9A-Fa-f]{6}$"))
                throw new JsonException("Settings contain an unsupported value.");
            error = null;
            return true;
        }
        catch (Exception exception) when (exception is JsonException or NotSupportedException)
        {
            settings = null;
            error = exception.Message;
            return false;
        }
    }

    public string[] GraphMetrics { get; set; } = ["cpu", "gpu", "memory", "cpu-wait"];

    public bool GraphCompareTrends { get; set; } = true;

    public int GraphRangeSeconds { get; set; } = 60;

    public SymbolSettings? Symbols { get; set; }

    /// <summary>User-sized table column widths by table key.</summary>
    public Dictionary<string, double[]> ColumnWidths { get; set; } = [];

    public static AppSettings Load() => Load(FilePath);

    internal static AppSettings Load(string filePath)
    {
        try
        {
            if (File.Exists(filePath))
            {
                var loaded = JsonSerializer.Deserialize(File.ReadAllText(filePath), SettingsJsonContext.Default.AppSettings) ?? new AppSettings();
                if (loaded.SampleIntervalMilliseconds is not (250 or 500 or 1000 or 2000))
                {
                    System.Diagnostics.Trace.WriteLine($"Invalid calculation interval {loaded.SampleIntervalMilliseconds}; using 1000 ms.");
                    loaded.SampleIntervalMilliseconds = 1000;
                }
                return loaded;
            }
        }
        catch (Exception exception) when (exception is IOException or JsonException or UnauthorizedAccessException)
        {
        }

        return new AppSettings();
    }

    public void Save() => TrySave(out _);

    public bool TrySave(out string? error) => TrySave(FilePath, out error);

    internal bool TrySave(string filePath, out string? error)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(filePath)!);
            var temporary = filePath + ".tmp";
            File.WriteAllText(temporary, JsonSerializer.Serialize(this, SettingsJsonContext.Default.AppSettings));
            File.Move(temporary, filePath, overwrite: true);
            error = null;
            return true;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            error = exception.Message;
            return false;
        }
    }
}

[JsonSourceGenerationOptions(WriteIndented = true)]
[JsonSerializable(typeof(AppSettings))]
internal sealed partial class SettingsJsonContext : JsonSerializerContext;
