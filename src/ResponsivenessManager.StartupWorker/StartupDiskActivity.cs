using System.Runtime.InteropServices;

namespace ResponsivenessManager.StartupWorker;

internal sealed class StartupDiskActivity : IDisposable
{
    private const uint MoreData = 0x800007D2;
    private const uint FormatDouble = 0x200;
    private nint query;
    private readonly nint counter;
    private nint buffer;
    private uint capacity;

    public StartupDiskActivity()
    {
        Status = PdhOpenQueryW(null, 0, out query);
        if (Status == 0)
            Status = PdhAddEnglishCounterW(query, @"\PhysicalDisk(*)\% Idle Time", 0, out counter);
    }

    public uint Status { get; private set; }

    public double? Sample()
    {
        if (counter == 0) return null;
        Status = PdhCollectQueryData(query);
        if (Status != 0) return null;
        var size = capacity;
        Status = PdhGetFormattedCounterArrayW(counter, FormatDouble, ref size, out var count, buffer);
        if (Status == MoreData && size > capacity && size <= 64 * 1024)
        {
            buffer = Marshal.ReAllocHGlobal(buffer, (nint)size);
            capacity = size;
            Status = PdhGetFormattedCounterArrayW(counter, FormatDouble, ref size, out count, buffer);
        }
        int stride = Marshal.SizeOf<CounterItem>();
        if (Status != 0 || count > capacity / stride) return null;

        double? busiest = null;
        for (int index = 0; index < count; index++)
        {
            var item = Marshal.PtrToStructure<CounterItem>(buffer + index * stride);
            if (string.Equals(Marshal.PtrToStringUni(item.Name), "_Total", StringComparison.OrdinalIgnoreCase)) continue;
            if (item.Status is not (0 or 1) || !double.IsFinite(item.Value) || item.Value < 0)
            {
                Status = item.Status;
                return null;
            }
            busiest = Math.Max(busiest ?? 0, Math.Clamp(100 - item.Value, 0, 100));
        }
        return busiest;
    }

    public void Dispose()
    {
        if (buffer != 0) Marshal.FreeHGlobal(buffer);
        if (query != 0) PdhCloseQuery(query);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct CounterItem
    {
        public nint Name;
        public uint Status;
        public double Value;
    }

    [DllImport("pdh.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern uint PdhOpenQueryW(string? source, nint userData, out nint query);

    [DllImport("pdh.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern uint PdhAddEnglishCounterW(nint query, string path, nint userData, out nint counter);

    [DllImport("pdh.dll")]
    private static extern uint PdhCollectQueryData(nint query);

    [DllImport("pdh.dll", ExactSpelling = true)]
    private static extern uint PdhGetFormattedCounterArrayW(nint counter, uint format, ref uint size, out uint count, nint items);

    [DllImport("pdh.dll")]
    private static extern uint PdhCloseQuery(nint query);
}
