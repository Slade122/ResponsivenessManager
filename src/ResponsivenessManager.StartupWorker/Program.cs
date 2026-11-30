using System.Diagnostics;
using System.Diagnostics.Eventing.Reader;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text.Json;
using System.Xml.Linq;
using ResponsivenessManager.Core.Startup;

namespace ResponsivenessManager.StartupWorker;

internal static class Program
{
    [STAThread]
    private static int Main(string[] args)
    {
        if (args.Length == 2 && args[0] is "probe" or "probe-usability")
        {
            using var probe = new ObservationWriter(Path.GetFullPath(args[1]), Guid.NewGuid().ToString("D"),
                1, DateTime.UtcNow, args[0] == "probe" ? "memory" : "usability", 10);
            if (args[0] == "probe") RunMemory(probe);
            else RunUsability(probe);
            return 0;
        }
        if (args.Length != 2 || args[0] is not ("memory" or "usability")) return 2;
        var directory = Path.GetFullPath(args[1]);
        var root = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
            "ResponsivenessManager", "StartupCapture") + '\\';
        if (!directory.StartsWith(root, StringComparison.OrdinalIgnoreCase) || !Guid.TryParse(Path.GetFileName(directory), out var id))
            return 2;
        try
        {
            for (var current = new DirectoryInfo(directory); current is not null &&
                current.FullName.Length >= root.TrimEnd('\\').Length; current = current.Parent)
                if ((current.Attributes & FileAttributes.ReparsePoint) != 0) throw new IOException("Observation path contains a reparse point.");
            using var manifest = JsonDocument.Parse(File.ReadAllText(Path.Combine(directory, "manifest.json")));
            var data = manifest.RootElement;
            if (data.GetProperty("Id").GetString() != id.ToString("D")) throw new InvalidDataException("Capture identity mismatch.");
            var state = data.GetProperty("State").GetString();
            if (state is not ("Armed" or "Recording")) return 0;
            var armedRecord = data.GetProperty("ArmedBootRecordId").GetInt64();
            using var eventReader = new EventLogReader(new EventLogQuery("System", PathType.LogName,
                "*[System[Provider[@Name='Microsoft-Windows-Kernel-Boot'] and EventID=27]]") { ReverseDirection = true });
            using var boot = eventReader.ReadEvent();
            if (boot?.RecordId is not { } bootId || bootId <= armedRecord || boot.TimeCreated is not { } bootTime) return 0;
            var bootType = XDocument.Parse(boot.ToXml()).Descendants().FirstOrDefault(element =>
                element.Name.LocalName == "Data" && (string?)element.Attribute("Name") == "BootType")?.Value;
            if (bootType is not ("0" or "1") || bootTime.ToUniversalTime() <= data.GetProperty("StartedUtc").GetDateTime().ToUniversalTime())
                return 0;
            if (args[0] == "usability" && WindowsIdentity.GetCurrent().User?.Value != data.GetProperty("OwnerSid").GetString())
                throw new UnauthorizedAccessException("Usability helper account does not match the capture owner.");
            var maximum = data.GetProperty("MaximumDurationSeconds").GetInt32();
            if (maximum is <= 0 or > 1200) throw new InvalidDataException("Invalid observation duration.");
            using var writer = new ObservationWriter(directory, id.ToString("D"), bootId, bootTime.ToUniversalTime(), args[0], maximum);
            if (args[0] == "memory") RunMemory(writer);
            else RunUsability(writer);
            return 0;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or
            JsonException or InvalidOperationException or EventLogException or System.ComponentModel.Win32Exception)
        {
            File.AppendAllText(Path.Combine(directory, $"{args[0]}-error.txt"), $"{DateTime.UtcNow:O} {exception}\n");
            return 1;
        }
    }

    private static void RunMemory(ObservationWriter writer)
    {
        using var self = Process.GetCurrentProcess();
        using var diskActivity = new StartupDiskActivity();
        var sample = 0;
        var cpuBaseline = Native.GetSystemTimes(out var idle, out var kernel, out var user);
        while (writer.Active)
        {
            var timer = Stopwatch.StartNew();
            var info = new Native.PerformanceInfo { Size = (uint)Marshal.SizeOf<Native.PerformanceInfo>() };
            var available = Native.GetPerformanceInfo(ref info, info.Size);
            var processes = new List<StartupObservedProcessMemory>();
            var unavailable = 0;
            if (sample % 5 == 0)
            {
                foreach (var process in Process.GetProcesses())
                {
                    using (process)
                    {
                        if (process.Id == 0) continue;
                        var handle = Native.OpenProcess(0x1000, false, process.Id);
                        if (handle == 0) { unavailable++; continue; }
                        try
                        {
                            if (!Native.GetProcessTimes(handle, out var created, out _, out _, out _)) { unavailable++; continue; }
                            var memory = new Native.ProcessMemory { Size = (uint)Marshal.SizeOf<Native.ProcessMemory>() };
                            var extended = Native.GetProcessMemoryInfo(handle, ref memory, memory.Size);
                            if (!extended)
                            {
                                memory.Size = 80;
                                if (!Native.GetProcessMemoryInfo(handle, ref memory, memory.Size)) { unavailable++; continue; }
                            }
                            processes.Add(new(process.Id, DateTime.FromFileTimeUtc((long)created),
                                (long)memory.PrivateUsage, (long)memory.WorkingSet, extended ? (long)memory.PrivateWorkingSet : null));
                        }
                        finally { Native.CloseHandle(handle); }
                    }
                }
            }
            double? cpu = null;
            var cpuRead = false;
            if (Native.GetSystemTimes(out var nextIdle, out var nextKernel, out var nextUser))
            {
                cpuRead = true;
                var total = (double)(nextKernel - kernel) + nextUser - user;
                if (cpuBaseline && nextKernel >= kernel && nextUser >= user && nextIdle >= idle && total > 0)
                    cpu = Math.Clamp((total - (nextIdle - idle)) / total * 100, 0, 100);
                idle = nextIdle; kernel = nextKernel; user = nextUser;
            }
            cpuBaseline = cpuRead;
            double? disk = diskActivity.Sample();
            timer.Stop();
            long Bytes(nuint pages) => checked((long)pages * (long)info.PageSize);
            writer.Write(new()
            {
                CaptureId = writer.Id, Kind = "memory",
                AvailableBytes = available ? Bytes(info.PhysicalAvailable) : null,
                PhysicalTotalBytes = available ? Bytes(info.PhysicalTotal) : null,
                CommitBytes = available ? Bytes(info.CommitTotal) : null,
                CommitLimitBytes = available ? Bytes(info.CommitLimit) : null,
                CpuPercent = sample == 0 ? null : cpu, DiskActivePercent = sample == 0 ? null : disk,
                CollectionMilliseconds = timer.Elapsed.TotalMilliseconds,
                Processes = processes.ToArray(),
                Detail = !cpuRead ? "GetSystemTimes failed; aggregate CPU is unavailable." : !available ? "GetPerformanceInfo failed." :
                    sample > 0 && disk is null ? $"Physical-disk activity unavailable (PDH status 0x{diskActivity.Status:X8})." :
                    unavailable > 0 ? $"{unavailable} process memory queries unavailable (access denied or process exited)." : null
            });
            sample++;
            Thread.Sleep(Math.Max(1, 1000 - (int)Math.Min(timer.ElapsedMilliseconds, 999)));
        }
        self.Refresh();
        writer.Write(new() { CaptureId = writer.Id, Kind = "collector-end",
            Detail = $"Memory helper CPU {self.TotalProcessorTime.TotalMilliseconds.ToString("0.0", CultureInfo.InvariantCulture)} ms; private commit {self.PrivateMemorySize64} bytes. Process snapshots every five seconds; observed peaks may miss transients." });
    }

    private static void RunUsability(ObservationWriter writer)
    {
        using var self = Process.GetCurrentProcess();
        Application.SetHighDpiMode(HighDpiMode.PerMonitorV2);
        using var context = new ApplicationContext();
        using var menu = new ContextMenuStrip();
        menu.Items.Add("Mark desktop usable", null, (_, _) =>
            writer.Write(new() { CaptureId = writer.Id, Kind = "user-usable",
                Detail = "User explicitly marked the desktop usable using the capture tray icon. Subjective observation, not app readiness." }));
        using var icon = new NotifyIcon
        {
            Icon = SystemIcons.Information, Text = "Startup recording: right-click to mark usable",
            ContextMenuStrip = menu, Visible = true
        };
        var consecutive = 0;
        var marked = false;
        using var timer = new System.Windows.Forms.Timer { Interval = 1000 };
        timer.Tick += (_, _) =>
        {
            if (!writer.Active) { context.ExitThread(); return; }
            var shell = Native.FindWindow("Shell_TrayWnd", null);
            var watch = Stopwatch.StartNew();
            var responded = shell != 0 && Native.SendMessageTimeout(shell, 0, 0, 0, 2 | 0x20, 200, out _) != 0;
            watch.Stop();
            var duration = responded ? watch.Elapsed.TotalMilliseconds : (double?)null;
            writer.Write(new() { CaptureId = writer.Id, Kind = "shell-response", ResponseMilliseconds = duration,
                Detail = shell == 0 ? "Shell taskbar window not found." : responded
                    ? "WM_NULL round-trip to Shell_TrayWnd; not visual/input latency." : "Shell message failed or exceeded 200 ms." });
            consecutive = duration is <= 100 ? consecutive + 1 : 0;
            if (!marked && consecutive == 5)
            {
                marked = true;
                writer.Write(new() { CaptureId = writer.Id, Kind = "shell-responsive",
                    Detail = "Five consecutive one-second probes answered WM_NULL within 100 ms. Narrow shell message responsiveness only; not desktop visibility or application readiness." });
            }
        };
        timer.Start();
        Application.Run(context);
        icon.Visible = false;
        self.Refresh();
        writer.Write(new() { CaptureId = writer.Id, Kind = "collector-end",
            Detail = $"Usability helper CPU {self.TotalProcessorTime.TotalMilliseconds.ToString("0.0", CultureInfo.InvariantCulture)} ms; private commit {self.PrivateMemorySize64} bytes. Probe latency is shell message response, not visual/input latency." });
    }
}

internal sealed class ObservationWriter : IDisposable
{
    private readonly string directory;
    private readonly StreamWriter output;
    private readonly Stopwatch clock = Stopwatch.StartNew();
    private readonly DateTime started = DateTime.UtcNow;
    private readonly DateTime boot;
    private readonly long bootRecord;
    private readonly int maximum;
    private readonly int session;
    private bool limited;
    public string Id { get; }
    public bool Active => !limited && clock.Elapsed.TotalSeconds < maximum &&
        started.Add(clock.Elapsed) < boot.AddSeconds(maximum) && !File.Exists(Path.Combine(directory, "observation-stop"));

    public ObservationWriter(string directory, string id, long bootRecord, DateTime boot, string kind, int maximum)
    {
        this.directory = directory; Id = id; this.bootRecord = bootRecord; this.boot = boot; this.maximum = maximum;
        using var self = Process.GetCurrentProcess();
        session = self.SessionId;
        output = new StreamWriter(new FileStream(Path.Combine(directory, $"{kind}.jsonl"), FileMode.CreateNew,
            FileAccess.Write, FileShare.Read | FileShare.Delete), new System.Text.UTF8Encoding(false)) { AutoFlush = true };
        Write(new() { CaptureId = id, Kind = "collector-start", Detail = $"{kind} helper started; no observations exist before this timestamp." });
    }

    public void Write(StartupObservationRecord record)
    {
        if (limited) return;
        record = record with
        {
            TimeUtc = started.Add(clock.Elapsed), BootUtc = boot, BootRecordId = bootRecord, SessionId = session
        };
        if (output.BaseStream.Position >= 32 * 1024 * 1024)
        {
            output.WriteLine(JsonSerializer.Serialize(record with
            {
                Kind = "collector-limit", Processes = [], Detail = "Observation file reached its 32 MB cap; later evidence is unavailable."
            }));
            limited = true;
            return;
        }
        output.WriteLine(JsonSerializer.Serialize(record));
    }

    public void Dispose() => output.Dispose();
}

internal static class Native
{
    [StructLayout(LayoutKind.Sequential)]
    internal struct ProcessMemory
    {
        public uint Size, PageFaults;
        public nuint PeakWorkingSet, WorkingSet, PeakPagedPool, PagedPool, PeakNonPagedPool, NonPagedPool,
            Pagefile, PeakPagefile, PrivateUsage, PrivateWorkingSet, SharedCommitUsage;
    }
    [StructLayout(LayoutKind.Sequential)]
    internal struct PerformanceInfo
    {
        public uint Size;
        public nuint CommitTotal, CommitLimit, CommitPeak, PhysicalTotal, PhysicalAvailable, SystemCache,
            KernelTotal, KernelPaged, KernelNonPaged, PageSize;
        public uint HandleCount, ProcessCount, ThreadCount;
    }
    [DllImport("kernel32.dll")] internal static extern nint OpenProcess(uint access, bool inherit, int id);
    [DllImport("kernel32.dll")] internal static extern bool CloseHandle(nint handle);
    [DllImport("kernel32.dll")] internal static extern bool GetProcessTimes(nint handle, out ulong created, out ulong exited, out ulong kernel, out ulong user);
    [DllImport("kernel32.dll")] internal static extern bool GetSystemTimes(out ulong idle, out ulong kernel, out ulong user);
    [DllImport("psapi.dll", SetLastError = true)] internal static extern bool GetProcessMemoryInfo(nint handle, ref ProcessMemory info, uint size);
    [DllImport("psapi.dll", SetLastError = true)] internal static extern bool GetPerformanceInfo(ref PerformanceInfo info, uint size);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] internal static extern nint FindWindow(string name, string? title);
    [DllImport("user32.dll", EntryPoint = "SendMessageTimeoutW", SetLastError = true)]
    internal static extern nint SendMessageTimeout(nint window, uint message, nint wparam, nint lparam, uint flags, uint timeout, out nint result);
}
