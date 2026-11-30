using System.Net;
using System.Runtime.InteropServices;
using System.ComponentModel;

namespace ResponsivenessManager.Core.ResourceMonitor;

/// <summary>
/// TCP connections and listening ports with owning processes (iphlpapi). Latency and loss come from per-connection
/// TCP ESTATS, the same in-memory statistics Resource Monitor enables; nothing persists after the connection closes.
/// </summary>
public sealed unsafe partial class NetworkTableCollector
{
    private const int AfInet = 2;
    private const int AfInet6 = 23;
    private const int TcpTableOwnerPidAll = 5;
    private const int UdpTableOwnerPid = 1;
    private const uint TcpStateListen = 2;
    private const uint TcpStateEstablished = 5;
    private const int EstatsData = 1;
    private const int EstatsPath = 3;
    private readonly Dictionary<(string Image, string Address, int Port, string Protocol), (string Status, long SampledAt)> firewallCache = [];
    private const long FirewallCacheMilliseconds = 30_000;
    public IReadOnlyList<string> LastReadErrors { get; private set; } = [];

    public (IReadOnlyList<TcpConnectionRow> Connections, IReadOnlyList<ListeningPortRow> Listening) Collect(Func<int, string?> imagePath)
    {
        var connections = new List<TcpConnectionRow>();
        var listening = new List<ListeningPortRow>();
        LastReadErrors = WithStateWarnings(ReadTables(
        [
            ("TCP IPv4", () => ReadTcp4(connections, listening, strict: true)),
            ("TCP IPv6", () => ReadTcp6(connections, listening, strict: true)),
            ("UDP IPv4", () => ReadUdp(AfInet, 12, listening, entry => (new IPAddress(*(uint*)entry).ToString(), Port(*(uint*)(entry + 4)), (int)*(uint*)(entry + 8)), strict: true)),
            ("UDP IPv6", () => ReadUdp(AfInet6, 28, listening, entry => (Address6((byte*)entry), Port(*(uint*)(entry + 20)), (int)*(uint*)(entry + 24)), strict: true))
        ]), connections);
        return (connections, [.. listening.Select(row => row with { Firewall = Firewall(row, imagePath) })]);
    }

    internal static IReadOnlyList<string> ReadTables(IEnumerable<(string Name, Action Read)> tables)
    {
        var errors = new List<string>();
        foreach (var (name, read) in tables)
        {
            try { read(); }
            catch (Exception exception) when (exception is Win32Exception or InvalidOperationException)
            {
                errors.Add($"{name}: {exception.Message}");
            }
        }
        return errors;
    }

    internal static IReadOnlyList<string> WithStateWarnings(IReadOnlyList<string> errors, IReadOnlyList<TcpConnectionRow> connections) =>
        connections.Any(row => row.State == "Unknown")
            ? [.. errors, "Windows returned unknown TCP states; connection and listening-port inventories may be incomplete."]
            : errors;

    /// <summary>Read-only process-filtered inventory; unlike Monitor, does not enable TCP ESTATS or inspect firewall rules.</summary>
    public (IReadOnlyList<TcpConnectionRow> Connections, IReadOnlyList<ListeningPortRow> Listening) CollectForProcess(int processId)
    {
        if (processId <= 0) throw new ArgumentOutOfRangeException(nameof(processId));
        var connections = new List<TcpConnectionRow>();
        var listening = new List<ListeningPortRow>();
        ReadTcp4(connections, listening, processId, false, true);
        ReadTcp6(connections, listening, processId, false, true);
        ReadUdp(AfInet, 12, listening, entry => (new IPAddress(*(uint*)entry).ToString(), Port(*(uint*)(entry + 4)), (int)*(uint*)(entry + 8)), processId, true);
        ReadUdp(AfInet6, 28, listening, entry => (Address6((byte*)entry), Port(*(uint*)(entry + 20)), (int)*(uint*)(entry + 24)), processId, true);
        LastReadErrors = WithStateWarnings([], connections);
        return (connections, listening);
    }

    internal static int Port(uint networkOrder) => (int)(((networkOrder & 0xFF) << 8) | ((networkOrder >> 8) & 0xFF));

    internal static string StateText(uint state) => state switch
    {
        1 => "Closed",
        2 => "Listen",
        3 => "Syn sent",
        4 => "Syn received",
        5 => "Established",
        6 => "Fin wait 1",
        7 => "Fin wait 2",
        8 => "Close wait",
        9 => "Closing",
        10 => "Last ack",
        11 => "Time wait",
        12 => "Delete TCB",
        _ => "Unknown",
    };

    internal static double? LossPercent(ulong retransmitted, ulong segmentsOut) =>
        segmentsOut == 0 ? null : Math.Min(100, retransmitted * 100.0 / segmentsOut);

    private static string Address6(byte* address)
    {
        var parsed = new IPAddress(new ReadOnlySpan<byte>(address, 16));
        return parsed.IsIPv4MappedToIPv6 ? parsed.MapToIPv4().ToString() : parsed.ToString();
    }

    private static byte[]? Table(bool tcp, int family, bool strict = false)
    {
        for (var attempt = 0; attempt < 4; attempt++)
        {
            uint size = 0;
            var initial = tcp ? GetExtendedTcpTable(null, ref size, 0, family, TcpTableOwnerPidAll, 0) : GetExtendedUdpTable(null, ref size, 0, family, UdpTableOwnerPid, 0);
            if (strict && initial is not 0 and not 122) throw new Win32Exception((int)initial);
            if (size == 0)
            {
                if (strict) throw new InvalidOperationException("Windows returned an empty network table buffer.");
                return null;
            }

            var buffer = new byte[size + 4096];
            size = (uint)buffer.Length;
            fixed (byte* pointer = buffer)
            {
                var result = tcp ? GetExtendedTcpTable(pointer, ref size, 0, family, TcpTableOwnerPidAll, 0) : GetExtendedUdpTable(pointer, ref size, 0, family, UdpTableOwnerPid, 0);
                if (result == 0)
                {
                    return buffer;
                }
                if (strict && result != 122) throw new Win32Exception((int)result);
            }
        }

        if (strict) throw new InvalidOperationException("Network table changed repeatedly while being read.");
        return null;
    }

    private static void ReadTcp4(List<TcpConnectionRow> connections, List<ListeningPortRow> listening, int? target = null, bool stats = true, bool strict = false)
    {
        if (Table(true, AfInet, strict) is not { } table)
        {
            return;
        }

        fixed (byte* pointer = table)
        {
            var count = *(uint*)pointer;
            for (var index = 0; index < count && 4 + (index + 1) * 24 <= table.Length; index++)
            {
                var row = pointer + 4 + index * 24;
                var state = *(uint*)row;
                var local = new IPAddress(*(uint*)(row + 4)).ToString();
                var localPort = Port(*(uint*)(row + 8));
                var processId = (int)*(uint*)(row + 20);
                if (target is not null && processId != target) continue;
                if (state == TcpStateListen)
                {
                    listening.Add(new ListeningPortRow(processId, local, localPort, "TCP", ""));
                    continue;
                }

                var (latency, loss) = stats && state == TcpStateEstablished ? PathStats(row, false) : (null, null);
                connections.Add(new TcpConnectionRow(processId, local, localPort, new IPAddress(*(uint*)(row + 12)).ToString(),
                    Port(*(uint*)(row + 16)), StateText(state), latency, loss));
            }
        }
    }

    private static void ReadTcp6(List<TcpConnectionRow> connections, List<ListeningPortRow> listening, int? target = null, bool stats = true, bool strict = false)
    {
        if (Table(true, AfInet6, strict) is not { } table)
        {
            return;
        }

        var tcpRow = stackalloc byte[52];
        fixed (byte* pointer = table)
        {
            var count = *(uint*)pointer;
            for (var index = 0; index < count && 4 + (index + 1) * 56 <= table.Length; index++)
            {
                // MIB_TCP6ROW_OWNER_PID: local[16] scope port remote[16] scope port state pid.
                var row = pointer + 4 + index * 56;
                var state = *(uint*)(row + 48);
                var local = Address6(row);
                var localPort = Port(*(uint*)(row + 20));
                var processId = (int)*(uint*)(row + 52);
                if (target is not null && processId != target) continue;
                if (state == TcpStateListen)
                {
                    listening.Add(new ListeningPortRow(processId, local, localPort, "TCPv6", ""));
                    continue;
                }

                double? latency = null, loss = null;
                if (stats && state == TcpStateEstablished)
                {
                    // MIB_TCP6ROW: state then the same address fields.
                    *(uint*)tcpRow = state;
                    Buffer.MemoryCopy(row, tcpRow + 4, 48, 48);
                    (latency, loss) = PathStats(tcpRow, true);
                }

                connections.Add(new TcpConnectionRow(processId, local, localPort, Address6(row + 24), Port(*(uint*)(row + 44)),
                    StateText(state), latency, loss));
            }
        }
    }

    private static void ReadUdp(int family, int rowSize, List<ListeningPortRow> listening, Func<nint, (string Address, int Port, int ProcessId)> read, int? target = null, bool strict = false)
    {
        if (Table(false, family, strict) is not { } table)
        {
            return;
        }

        fixed (byte* pointer = table)
        {
            var count = *(uint*)pointer;
            for (var index = 0; index < count && 4 + (index + 1) * rowSize <= table.Length; index++)
            {
                var (address, port, processId) = read((nint)(pointer + 4 + index * rowSize));
                if (target is not null && processId != target) continue;
                listening.Add(new ListeningPortRow(processId, address, port, family == AfInet ? "UDP" : "UDPv6", ""));
            }
        }
    }

    private static (double? LatencyMs, double? LossPercent) PathStats(byte* row, bool ipv6)
    {
        // MIB_TCPROW is the first 20 bytes of MIB_TCPROW_OWNER_PID.
        var enable = (byte)1;
        if (Set(row, EstatsPath, &enable, ipv6) != 0)
        {
            return (null, null);
        }

        var path = stackalloc uint[40];
        if (Get(row, EstatsPath, path, 160, ipv6) != 0)
        {
            return (null, null);
        }

        const int PacketsRetransmitted = 5, SmoothedRtt = 27, RttSamples = 32;
        double? latency = path[RttSamples] == 0 ? null : path[SmoothedRtt];
        double? loss = null;
        if (Set(row, EstatsData, &enable, ipv6) == 0)
        {
            var data = stackalloc byte[96];
            if (Get(row, EstatsData, data, 96, ipv6) == 0)
            {
                loss = LossPercent(path[PacketsRetransmitted], *(ulong*)(data + 8));
            }
        }

        return (latency, loss);
    }

    private static uint Set(byte* row, int type, byte* enable, bool ipv6) =>
        ipv6 ? SetPerTcp6ConnectionEStats(row, type, enable, 0, 1, 0) : SetPerTcpConnectionEStats(row, type, enable, 0, 1, 0);

    private static uint Get(byte* row, int type, void* rod, uint size, bool ipv6) =>
        ipv6 ? GetPerTcp6ConnectionEStats(row, type, null, 0, 0, null, 0, 0, rod, 0, size)
            : GetPerTcpConnectionEStats(row, type, null, 0, 0, null, 0, 0, rod, 0, size);

    private string Firewall(ListeningPortRow row, Func<int, string?> imagePath) =>
        FirewallStatus(row, imagePath(row.ProcessId) ?? "", Environment.TickCount64, QueryFirewall);

    internal string FirewallStatus(ListeningPortRow row, string image, long now, Func<ListeningPortRow, string, string> query)
    {
        var key = (image, row.Address, row.Port, row.Protocol);
        if (firewallCache.TryGetValue(key, out var cached) && now >= cached.SampledAt && now - cached.SampledAt < FirewallCacheMilliseconds)
        {
            return cached.Status;
        }

        var status = query(row, image);
        if (firewallCache.Count >= 4096)
        {
            // UDP listeners churn through ephemeral ports; start over rather than grow for the life of the app.
            firewallCache.Clear();
        }

        firewallCache[key] = (status, now);
        return status;
    }

    private static string QueryFirewall(ListeningPortRow row, string image)
    {
        var status = "Unknown";
        try
        {
            var type = Type.GetTypeFromProgID("HNetCfg.FwMgr");
            if (type is not null && image.Length > 0 && Activator.CreateInstance(type) is { } manager)
            {
                try
                {
                    // INetFwMgr::IsPortAllowed(image, ipVersion, port, localAddress, protocol, out allowed, out restricted).
                    var arguments = new object?[] { image, row.Protocol.EndsWith("v6") ? 1 : 0, row.Port, FirewallAddress(row.Address), row.Protocol.StartsWith("TCP") ? 6 : 17, null, null };
                    var modifier = new System.Reflection.ParameterModifier(7);
                    modifier[5] = true;
                    modifier[6] = true;
                    type.InvokeMember("IsPortAllowed", System.Reflection.BindingFlags.InvokeMethod, null, manager, arguments, [modifier], null, null);
                    if (arguments[5] is bool allowed && arguments[6] is bool restricted)
                        status = FirewallText(allowed, restricted);
                    else
                        System.Diagnostics.Trace.WriteLine("Windows Firewall returned an invalid port status.");
                }
                finally
                {
                    Marshal.FinalReleaseComObject(manager);
                }
            }
        }
        catch (Exception exception) when (exception is COMException or System.Reflection.TargetInvocationException or MissingMethodException or InvalidCastException)
        {
            System.Diagnostics.Trace.WriteLine($"Windows Firewall port status unavailable: {exception.Message}");
        }

        return status;
    }

    internal static string? FirewallAddress(string address) => address is "0.0.0.0" or "::" ? null : address;

    internal static string FirewallText(bool allowed, bool restricted) =>
        allowed ? restricted ? "Allowed, restricted" : "Allowed, not restricted" : "Not allowed";

    [LibraryImport("iphlpapi.dll")]
    private static partial uint GetExtendedTcpTable(void* table, ref uint size, int order, int family, int tableClass, uint reserved);

    [LibraryImport("iphlpapi.dll")]
    private static partial uint GetExtendedUdpTable(void* table, ref uint size, int order, int family, int tableClass, uint reserved);

    [LibraryImport("iphlpapi.dll")]
    private static partial uint SetPerTcpConnectionEStats(void* row, int type, void* rw, uint rwVersion, uint rwSize, uint offset);

    [LibraryImport("iphlpapi.dll")]
    private static partial uint SetPerTcp6ConnectionEStats(void* row, int type, void* rw, uint rwVersion, uint rwSize, uint offset);

    [LibraryImport("iphlpapi.dll")]
    private static partial uint GetPerTcpConnectionEStats(void* row, int type, void* rw, uint rwVersion, uint rwSize, void* ros,
        uint rosVersion, uint rosSize, void* rod, uint rodVersion, uint rodSize);

    [LibraryImport("iphlpapi.dll")]
    private static partial uint GetPerTcp6ConnectionEStats(void* row, int type, void* rw, uint rwVersion, uint rwSize, void* ros,
        uint rosVersion, uint rosSize, void* rod, uint rodVersion, uint rodSize);
}
