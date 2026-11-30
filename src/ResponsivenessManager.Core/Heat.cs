namespace ResponsivenessManager.Core;

public enum Severity
{
    Good,
    Notice,
    Warning,
    Problem,
}

/// <summary>Maps a value onto 0 (good) .. 1 (problem) in either direction; mirrors FrameOverlay's heat scales.</summary>
public readonly record struct HeatScale(double Good, double Bad)
{
    public double Level(double value) => Good == Bad ? 0 : Math.Clamp((value - Good) / (Bad - Good), 0, 1);

    public Severity Severity(double value) => Heat.SeverityOf(Level(value));
}

public readonly record struct HeatColor(byte Red, byte Green, byte Blue);

public static class Heat
{
    private const double Levels = 24;

    private static readonly (double Position, double Red, double Green, double Blue)[] Stops =
    [
        (0, 61, 220, 132),
        (0.35, 190, 225, 70),
        (0.55, 245, 213, 71),
        (0.78, 255, 149, 64),
        (1, 255, 77, 77),
    ];

    public static readonly HeatScale Fps = new(120, 30);
    public static readonly HeatScale FrameTime = new(8.33, 33.3);
    public static readonly HeatScale Latency = new(20, 80);
    public static readonly HeatScale Load = new(60, 98);
    public static readonly HeatScale CoreLoad = new(75, 99);
    public static readonly HeatScale CpuLimit = new(100, 80);
    public static readonly HeatScale GpuPower = new(85, 100);
    public static readonly HeatScale DpcCorePercent = new(5, 30);
    public static readonly HeatScale DpcLongestMs = new(0.1, 1.0);
    /// <summary>Unexplained probe gaps per minute (probe watches ~1% of one core).</summary>
    public static readonly HeatScale HiddenStalls = new(5, 30);
    public static readonly HeatScale HiddenStallUs = new(250, 1000);
    public static readonly HeatScale Wake = new(1, 5);
    /// <summary>99th-percentile time a ready thread waited for a core, machine-wide (ms).</summary>
    public static readonly HeatScale CpuWait = new(1, 5);
    /// <summary>Milliseconds per second a process's threads spent ready but waiting for a core.</summary>
    public static readonly HeatScale ProcessCpuWait = new(1, 5);
    public static readonly HeatScale UiResponse = new(20, 200);
    public static readonly HeatScale HardFaults = new(100, 2000);
    public static readonly HeatScale ProcessHardFaults = new(20, 500);
    public static readonly HeatScale DiskLatency = new(5, 50);
    public static readonly HeatScale FilterLongestMs = new(1, 16);
    public static readonly HeatScale Hitches = new(0, 10);
    public static readonly HeatScale HitchFrameMs = new(25, 100);
    public static readonly HeatScale Jitter = new(2, 20);
    public static readonly HeatScale Loss = new(0, 2);
    public static readonly HeatScale ProcessCpu = new(10, 60);
    public static readonly HeatScale Memory = new(70, 95);
    public static readonly HeatScale GpuTemperature = new(65, 90);
    public static readonly HeatScale CpuTemperature = new(70, 95);
    public static readonly HeatScale PowerLimitUse = new(80, 98);
    public static readonly HeatScale ThermalHeadroom = new(15, 3);
    public static readonly HeatScale MotherboardTemperature = new(55, 80);

    /// <summary>A saturated core below this share of base clock is reported as limited.</summary>
    public const double SaturatedCoreBelowBaseFraction = 0.95;
    public static readonly HeatScale Rtt = new(30, 150);
    public static readonly HeatScale ProcessGpu = new(50, 98);

    public static Severity SeverityOf(double level) => level switch
    {
        < 0.35 => Core.Severity.Good,
        < 0.55 => Core.Severity.Notice,
        < 0.78 => Core.Severity.Warning,
        _ => Core.Severity.Problem,
    };

    public static double LevelOf(Severity severity) => severity switch
    {
        Core.Severity.Good => 0,
        Core.Severity.Notice => 0.45,
        Core.Severity.Warning => 0.7,
        _ => 1,
    };

    public static HeatColor Color(double level)
    {
        level = Math.Round(Math.Clamp(level, 0, 1) * Levels) / Levels;
        for (var index = 1; index < Stops.Length; index++)
        {
            var upper = Stops[index];
            if (level > upper.Position)
            {
                continue;
            }

            var lower = Stops[index - 1];
            var fraction = (level - lower.Position) / (upper.Position - lower.Position);
            byte Mix(double from, double to) => (byte)Math.Round(from + (to - from) * fraction);
            return new HeatColor(Mix(lower.Red, upper.Red), Mix(lower.Green, upper.Green), Mix(lower.Blue, upper.Blue));
        }

        var last = Stops[^1];
        return new HeatColor((byte)last.Red, (byte)last.Green, (byte)last.Blue);
    }
}


public static class HeatPalette
{
    private static readonly HeatColor[] ColorblindSafe = [new(45, 120, 190), new(245, 190, 65), new(190, 65, 45)];
    private static readonly HeatColor[] HighContrast = [new(0, 170, 90), new(255, 210, 0), new(220, 0, 0)];

    public static HeatColor Color(double level, string palette = "Default")
    {
        var stops = palette switch
        {
            "Colorblind-safe" => ColorblindSafe,
            "High contrast" => HighContrast,
            _ => null,
        };
        if (stops is null) return Heat.Color(level);
        level = Math.Clamp(level, 0, 1);
        var segment = level < 0.5 ? 0 : 1;
        var fraction = (level - segment * 0.5) * 2;
        var start = stops[segment];
        var end = stops[segment + 1];
        byte Mix(byte from, byte to) => (byte)Math.Round(from + (to - from) * fraction);
        return new(Mix(start.Red, end.Red), Mix(start.Green, end.Green), Mix(start.Blue, end.Blue));
    }
}
