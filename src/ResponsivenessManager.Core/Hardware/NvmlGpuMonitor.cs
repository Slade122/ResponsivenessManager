using System.Diagnostics;
using System.Runtime.InteropServices;

namespace ResponsivenessManager.Core.Hardware;

public sealed record NvmlGpuSample(
    DateTime Time,
    int Index,
    string Name,
    string? BusId,
    int? PerformanceState,
    double? GraphicsClockMHz,
    double? MemoryClockMHz,
    double? PowerWatts,
    double? PowerLimitWatts,
    double? TemperatureCelsius,
    double? UtilizationPercent,
    double? MemoryUtilizationPercent,
    ulong? ClockEventReasons,
    int? PcieGeneration,
    int? PcieWidth,
    int? PcieMaxGeneration,
    int? PcieMaxWidth,
    long? PcieReplays,
    double? FanPercent,
    long? MemoryUsedBytes = null,
    long? MemoryTotalBytes = null)
{
    /// <summary>NVML PCIe throughput (GPU to CPU / CPU to GPU) over a ~20 ms window, bytes per second.</summary>
    public double? PcieTransmitBytesPerSecond { get; init; }
    public double? PcieReceiveBytesPerSecond { get; init; }

    public double? PcieLinkUsePercent =>
        PcieTransmitBytesPerSecond is { } transmit && PcieReceiveBytesPerSecond is { } receive && PcieGeneration is { } generation && PcieWidth is { } width &&
        PcieLink.Bandwidth(generation, width) is > 0 and var capacity
            ? Math.Min(100, Math.Max(transmit, receive) / capacity * 100)
            : null;

    public IReadOnlyList<string> Reasons => NvmlGpuMonitor.DecodeReasons(ClockEventReasons ?? 0);

    // Unknown flags do not establish throttling; idle and configured clocks are also excluded.
    public bool Throttled => ((ClockEventReasons ?? 0) & 0xFCUL) != 0;
}

public sealed record GpuStateChange(
    DateTime Time,
    int Index,
    int? FromState,
    int? ToState,
    double? FromMemoryClockMHz,
    double? ToMemoryClockMHz);

public sealed class NvmlGpuMonitor : IDisposable
{
    private const int Success = 0;
    private const uint ClockGraphics = 0;
    private const uint ClockSm = 1;
    private const uint ClockMemory = 2;
    private const uint ClockVideo = 3;
    private const int FastPollMilliseconds = 50;
    private const int SlowPollMilliseconds = 100;
    private const int FullSampleMilliseconds = 1000;
    private const int MaximumChanges = 20_000;
    private static readonly TimeSpan ChangeRetention = TimeSpan.FromMinutes(10);

    private readonly object _sync = new();
    private readonly List<Device> _devices = [];
    private readonly List<GpuStateChange> _changes = [];
    private readonly Dictionary<int, ObservationState> _observations = [];
    private IReadOnlyList<NvmlGpuSample> _latest = [];
    private Thread? _thread;
    private Thread? _throughputThread;
    private readonly Dictionary<int, (double? Transmit, double? Receive)> _throughput = [];
    private IntPtr _library;
    private bool _initialized;
    private volatile bool _disposed;
    private string? _status;
    private int _pollIntervalMilliseconds = FastPollMilliseconds;
    private long _lastFastPollDurationBits;

    private NvmlInitDelegate? _init;
    private NvmlShutdownDelegate? _shutdown;
    private DeviceCountDelegate? _getDeviceCount;
    private DeviceByIndexDelegate? _getDeviceByIndex;
    private DeviceNameDelegate? _getDeviceName;
    private PciInfoDelegate? _getPciInfo;
    private PerformanceStateDelegate? _getPerformanceState;
    private ClockInfoDelegate? _getClockInfo;
    private PowerUsageDelegate? _getPowerUsage;
    private PowerUsageDelegate? _getPowerLimit;
    private TemperatureDelegate? _getTemperature;
    private UtilizationDelegate? _getUtilization;
    private ClockReasonsDelegate? _getClockReasons;
    private PcieValueDelegate? _getCurrentPcieGeneration;
    private PcieValueDelegate? _getCurrentPcieWidth;
    private PcieValueDelegate? _getMaxPcieGeneration;
    private PcieValueDelegate? _getMaxPcieWidth;
    private PcieValueDelegate? _getPcieReplays;
    private FanSpeedDelegate? _getFanSpeed;
    private MemoryInfoDelegate? _getMemoryInfo;
    private PcieThroughputDelegate? _getPcieThroughput;

    public NvmlGpuMonitor() => Initialize();

    public bool Available => _initialized && _devices.Count > 0;
    public string? Status => _status;

    public IReadOnlyList<NvmlGpuSample> Latest
    {
        get { lock (_sync) return _latest; }
    }

    internal int PollIntervalMilliseconds => _pollIntervalMilliseconds;

    internal double LastFastPollDurationMilliseconds =>
        BitConverter.Int64BitsToDouble(Interlocked.Read(ref _lastFastPollDurationBits));

    public void Start()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (!Available || _thread is not null) return;

        foreach (var device in _devices)
            device.ReplayBaseline = ReadLong(_getPcieReplays, device.Handle);

        _thread = new Thread(PollLoop)
        {
            IsBackground = true,
            Priority = ThreadPriority.Normal,
            Name = "NVML GPU monitor"
        };
        _thread.Start();
        if (_getPcieThroughput is null) return;
        // Each throughput read blocks inside the driver (measured ~62 ms per tx+rx pair, ~0.5 ms CPU), so it must not delay the 50 ms state poll.
        _throughputThread = new Thread(ThroughputLoop)
        {
            IsBackground = true,
            Priority = ThreadPriority.BelowNormal,
            Name = "NVML PCIe throughput"
        };
        _throughputThread.Start();
    }

    public IReadOnlyList<GpuStateChange> ChangesBetween(DateTime from, DateTime to)
    {
        lock (_sync) return _changes.Where(change => change.Time >= from && change.Time <= to).ToArray();
    }

    public int ChangesInLast(TimeSpan span)
    {
        var cutoff = DateTime.Now - span;
        lock (_sync) return _changes.Count(change => change.Time >= cutoff);
    }

    public int ChangesInLast(TimeSpan span, int index)
    {
        var cutoff = DateTime.Now - span;
        lock (_sync) return _changes.Count(change => change.Index == index && change.Time >= cutoff);
    }

    public long ReplaysSinceStart(int index)
    {
        var device = _devices.FirstOrDefault(candidate => candidate.Index == index);
        if (device is null) return 0;
        var current = Latest.FirstOrDefault(sample => sample.Index == index)?.PcieReplays;
        return current.HasValue && device.ReplayBaseline.HasValue
            ? Math.Max(0, current.Value - device.ReplayBaseline.Value)
            : 0;
    }

    internal void Observe(int index, int? state, double? memoryClock, DateTime time)
    {
        lock (_sync)
        {
            if (!_observations.TryGetValue(index, out var previous))
            {
                previous = new ObservationState();
                _observations.Add(index, previous);
            }

            var stateChanged = previous.State.HasValue && state.HasValue && previous.State != state;
            var memoryChanged = previous.MemoryClock.HasValue && memoryClock.HasValue &&
                Math.Abs(previous.MemoryClock.Value - memoryClock.Value) >= 100;
            if (stateChanged || memoryChanged)
            {
                _changes.Add(new GpuStateChange(time, index, previous.State, state,
                    previous.MemoryClock, memoryClock));
                if (_changes.Count > MaximumChanges) _changes.RemoveAt(0);
                var cutoff = time - ChangeRetention;
                while (_changes.Count > 0 && _changes[0].Time < cutoff) _changes.RemoveAt(0);
            }

            if (state.HasValue) previous.State = state;
            if (memoryClock.HasValue) previous.MemoryClock = memoryClock;
        }
    }

    internal static IReadOnlyList<string> DecodeReasons(ulong mask)
    {
        List<string> reasons = [];
        if ((mask & 0x1) != 0) reasons.Add("idle");
        if ((mask & 0x2) != 0) reasons.Add("app clock setting");
        if ((mask & 0x4) != 0) reasons.Add("software power cap");
        if ((mask & 0x8) != 0) reasons.Add("hardware slowdown");
        if ((mask & 0x10) != 0) reasons.Add("sync boost");
        if ((mask & 0x20) != 0) reasons.Add("software thermal");
        if ((mask & 0x40) != 0) reasons.Add("hardware thermal");
        if ((mask & 0x80) != 0) reasons.Add("hardware power brake");
        if ((mask & 0x100) != 0) reasons.Add("display clock setting");
        var unknown = mask & ~0x1FFUL;
        if (unknown != 0) reasons.Add($"unrecognized flags (0x{unknown:X})");
        return reasons;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        // A sampler thread still inside an NVML call would fault if the library were unloaded under it.
        if (_thread is not null && !_thread.Join(TimeSpan.FromSeconds(3))) return;
        if (_throughputThread is not null && !_throughputThread.Join(TimeSpan.FromSeconds(3))) return;
        if (_initialized) _shutdown?.Invoke();
        if (_library != IntPtr.Zero) NativeLibrary.Free(_library);
        _library = IntPtr.Zero;
        GC.SuppressFinalize(this);
    }

    private void Initialize()
    {
        if (!NativeLibrary.TryLoad("nvml.dll", out _library) &&
            !NativeLibrary.TryLoad(@"C:\Program Files\NVIDIA Corporation\NVSMI\nvml.dll", out _library))
        {
            _status = "nvml.dll was not found.";
            return;
        }

        _init = Load<NvmlInitDelegate>("nvmlInit_v2");
        _shutdown = Load<NvmlShutdownDelegate>("nvmlShutdown");
        _getDeviceCount = Load<DeviceCountDelegate>("nvmlDeviceGetCount_v2");
        _getDeviceByIndex = Load<DeviceByIndexDelegate>("nvmlDeviceGetHandleByIndex_v2");
        _getDeviceName = Load<DeviceNameDelegate>("nvmlDeviceGetName");
        _getPciInfo = Load<PciInfoDelegate>("nvmlDeviceGetPciInfo_v3");
        _getPerformanceState = Load<PerformanceStateDelegate>("nvmlDeviceGetPerformanceState");
        _getClockInfo = Load<ClockInfoDelegate>("nvmlDeviceGetClockInfo");
        _getPowerUsage = Load<PowerUsageDelegate>("nvmlDeviceGetPowerUsage");
        _getPowerLimit = Load<PowerUsageDelegate>("nvmlDeviceGetEnforcedPowerLimit");
        _getTemperature = Load<TemperatureDelegate>("nvmlDeviceGetTemperature");
        _getUtilization = Load<UtilizationDelegate>("nvmlDeviceGetUtilizationRates");
        _getClockReasons = Load<ClockReasonsDelegate>("nvmlDeviceGetCurrentClocksEventReasons")
            ?? Load<ClockReasonsDelegate>("nvmlDeviceGetCurrentClocksThrottleReasons");
        _getCurrentPcieGeneration = Load<PcieValueDelegate>("nvmlDeviceGetCurrPcieLinkGeneration");
        _getCurrentPcieWidth = Load<PcieValueDelegate>("nvmlDeviceGetCurrPcieLinkWidth");
        _getMaxPcieGeneration = Load<PcieValueDelegate>("nvmlDeviceGetMaxPcieLinkGeneration");
        _getMaxPcieWidth = Load<PcieValueDelegate>("nvmlDeviceGetMaxPcieLinkWidth");
        _getPcieReplays = Load<PcieValueDelegate>("nvmlDeviceGetPcieReplayCounter");
        _getFanSpeed = Load<FanSpeedDelegate>("nvmlDeviceGetFanSpeed");
        _getMemoryInfo = Load<MemoryInfoDelegate>("nvmlDeviceGetMemoryInfo");
        _getPcieThroughput = Load<PcieThroughputDelegate>("nvmlDeviceGetPcieThroughput");

        if (_init is null || _getDeviceCount is null || _getDeviceByIndex is null)
        {
            _status = "NVML is missing required initialization or device enumeration exports.";
            ReleaseLibrary();
            return;
        }

        if (_init() != Success)
        {
            _status = "NVML initialization failed.";
            ReleaseLibrary();
            return;
        }

        _initialized = true;
        if (_getDeviceCount(out var count) != Success || count == 0)
        {
            _status = "NVML initialized, but no NVIDIA GPUs were found.";
            return;
        }

        var nameBuffer = Marshal.AllocHGlobal(96);
        var pciBuffer = Marshal.AllocHGlobal(128);
        try
        {
            for (uint index = 0; index < count; index++)
            {
                if (_getDeviceByIndex(index, out var handle) != Success) continue;
                var name = "NVIDIA GPU";
                string? busId = null;
                if (_getDeviceName?.Invoke(handle, nameBuffer, 96) == Success)
                    name = Marshal.PtrToStringUTF8(nameBuffer) ?? name;
                if (_getPciInfo?.Invoke(handle, pciBuffer) == Success)
                    busId = Marshal.PtrToStringUTF8(pciBuffer);
                var gpuIndex = (int)index;
                _devices.Add(new Device(gpuIndex, handle, name, busId));
                _observations.Add(gpuIndex, new ObservationState());
            }
        }
        finally
        {
            Marshal.FreeHGlobal(nameBuffer);
            Marshal.FreeHGlobal(pciBuffer);
        }

        if (_devices.Count == 0) _status = "NVML initialized, but GPU handles could not be read.";
    }

    private T? Load<T>(string name) where T : Delegate =>
        NativeLibrary.TryGetExport(_library, name, out var address)
            ? Marshal.GetDelegateForFunctionPointer<T>(address)
            : null;

    private void PollLoop()
    {
        var nextFullSample = Stopwatch.GetTimestamp();
        while (!_disposed)
        {
            var started = Stopwatch.GetTimestamp();
            var now = DateTime.Now;
            foreach (var device in _devices)
                Observe(device.Index, ReadPerformanceState(device.Handle), ReadClock(device.Handle, ClockMemory), now);

            var elapsed = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
            Interlocked.Exchange(ref _lastFastPollDurationBits, BitConverter.DoubleToInt64Bits(elapsed));
            if (elapsed > 0.3) _pollIntervalMilliseconds = SlowPollMilliseconds;

            if (Stopwatch.GetTimestamp() >= nextFullSample)
            {
                PublishFullSamples(DateTime.Now);
                nextFullSample = Stopwatch.GetTimestamp() + (long)(FullSampleMilliseconds * (double)Stopwatch.Frequency / 1000);
            }

            var remaining = _pollIntervalMilliseconds - (int)Stopwatch.GetElapsedTime(started).TotalMilliseconds;
            if (remaining > 0) Thread.Sleep(remaining);
        }
    }

    private void PublishFullSamples(DateTime time)
    {
        List<NvmlGpuSample> samples = new(_devices.Count);
        Dictionary<int, (double? Transmit, double? Receive)> throughput;
        lock (_sync) throughput = new(_throughput);
        foreach (var device in _devices)
        {
            var graphicsClock = ReadClock(device.Handle, ClockGraphics);
            _ = ReadClock(device.Handle, ClockSm);
            var memoryClock = ReadClock(device.Handle, ClockMemory);
            _ = ReadClock(device.Handle, ClockVideo);
            var utilization = ReadUtilization(device.Handle);
            var memory = ReadMemoryInfo(device.Handle);
            var reasons = ReadClockReasons(device.Handle);
            samples.Add(new NvmlGpuSample(time, device.Index, device.Name, device.BusId,
                ReadPerformanceState(device.Handle), graphicsClock, memoryClock,
                ToWatts(ReadUInt(_getPowerUsage, device.Handle)), ToWatts(ReadUInt(_getPowerLimit, device.Handle)),
                ReadTemperature(device.Handle), utilization?.Gpu, utilization?.Memory, reasons,
                ReadInt(_getCurrentPcieGeneration, device.Handle), ReadInt(_getCurrentPcieWidth, device.Handle),
                ReadInt(_getMaxPcieGeneration, device.Handle), ReadInt(_getMaxPcieWidth, device.Handle),
                ReadLong(_getPcieReplays, device.Handle), ReadFanSpeed(device.Handle),
                memory?.Used, memory?.Total)
            {
                PcieTransmitBytesPerSecond = throughput.TryGetValue(device.Index, out var link) ? link.Transmit : null,
                PcieReceiveBytesPerSecond = link.Receive,
            });
        }

        lock (_sync) _latest = samples;
    }

    private void ThroughputLoop()
    {
        while (!_disposed)
        {
            var started = Stopwatch.GetTimestamp();
            foreach (var device in _devices)
            {
                if (_disposed) return;
                var transmit = ReadThroughput(device.Handle, 0);
                var receive = ReadThroughput(device.Handle, 1);
                lock (_sync) _throughput[device.Index] = (transmit, receive);
            }
            var remaining = FullSampleMilliseconds - (int)Stopwatch.GetElapsedTime(started).TotalMilliseconds;
            if (remaining > 0) Thread.Sleep(remaining);
        }
    }

    // NVML reports KiB/s.
    private double? ReadThroughput(IntPtr handle, uint counter) =>
        _getPcieThroughput is not null && _getPcieThroughput(handle, counter, out var value) == Success ? value * 1024d : null;

    private int? ReadPerformanceState(IntPtr handle)
    {
        if (_getPerformanceState is null || _getPerformanceState(handle, out var state) != Success || state is < 0 or > 15)
            return null;
        return state;
    }

    private double? ReadClock(IntPtr handle, uint type) =>
        _getClockInfo is not null && _getClockInfo(handle, type, out var value) == Success ? value : null;

    private double? ReadTemperature(IntPtr handle) =>
        _getTemperature is not null && _getTemperature(handle, 0, out var value) == Success ? value : null;

    private (double Gpu, double Memory)? ReadUtilization(IntPtr handle)
    {
        if (_getUtilization is null || _getUtilization(handle, out var utilization) != Success) return null;
        return (utilization.Gpu, utilization.Memory);
    }

    private ulong? ReadClockReasons(IntPtr handle) =>
        _getClockReasons is not null && _getClockReasons(handle, out var reasons) == Success ? reasons : null;

    private double? ReadFanSpeed(IntPtr handle) =>
        _getFanSpeed is not null && _getFanSpeed(handle, out var speed) == Success ? speed : null;

    private (long Used, long Total)? ReadMemoryInfo(IntPtr handle)
    {
        if (_getMemoryInfo is null || _getMemoryInfo(handle, out var memory) != Success ||
            memory.Total == 0 || memory.Total > long.MaxValue || memory.Used > long.MaxValue)
            return null;
        return ((long)memory.Used, (long)memory.Total);
    }

    private static double? ToWatts(uint? milliwatts) => milliwatts / 1000d;

    private static uint? ReadUInt(PowerUsageDelegate? function, IntPtr handle) =>
        function is not null && function(handle, out var value) == Success ? value : null;

    private static int? ReadInt(PcieValueDelegate? function, IntPtr handle) =>
        function is not null && function(handle, out var value) == Success ? checked((int)value) : null;

    private static long? ReadLong(PcieValueDelegate? function, IntPtr handle) =>
        function is not null && function(handle, out var value) == Success ? value : null;

    private void ReleaseLibrary()
    {
        if (_library == IntPtr.Zero) return;
        NativeLibrary.Free(_library);
        _library = IntPtr.Zero;
    }

    private sealed class Device(int index, IntPtr handle, string name, string? busId)
    {
        public int Index { get; } = index;
        public IntPtr Handle { get; } = handle;
        public string Name { get; } = name;
        public string? BusId { get; } = busId;
        public long? ReplayBaseline { get; set; }
    }

    private sealed class ObservationState
    {
        public int? State { get; set; }
        public double? MemoryClock { get; set; }
    }

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int NvmlInitDelegate();
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int NvmlShutdownDelegate();
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int DeviceCountDelegate(out uint count);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int DeviceByIndexDelegate(uint index, out IntPtr device);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int DeviceNameDelegate(IntPtr device, IntPtr name, uint length);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int PciInfoDelegate(IntPtr device, IntPtr pciInfo);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int PerformanceStateDelegate(IntPtr device, out int state);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int ClockInfoDelegate(IntPtr device, uint type, out uint clock);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int PowerUsageDelegate(IntPtr device, out uint value);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int TemperatureDelegate(IntPtr device, uint sensor, out uint temperature);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int UtilizationDelegate(IntPtr device, out UtilizationRates utilization);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int ClockReasonsDelegate(IntPtr device, out ulong reasons);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int PcieValueDelegate(IntPtr device, out uint value);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int FanSpeedDelegate(IntPtr device, out uint speed);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int MemoryInfoDelegate(IntPtr device, out MemoryInfo memory);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int PcieThroughputDelegate(IntPtr device, uint counter, out uint value);

    [StructLayout(LayoutKind.Sequential)]
    private struct UtilizationRates
    {
        public uint Gpu;
        public uint Memory;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MemoryInfo
    {
        public ulong Total;
        public ulong Free;
        public ulong Used;
    }
}
