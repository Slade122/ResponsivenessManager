using System.ComponentModel;
using System.Diagnostics;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Runtime.InteropServices;

namespace ResponsivenessManager.Core.Hardware;

public sealed record NetworkInterfaceTotals(ulong ReceiveBytes, ulong SendBytes, ulong ReceivePackets, ulong SendPackets,
    ulong ReceiveErrors, ulong SendErrors, ulong ReceiveDiscards, ulong SendDiscards);

public sealed record NetworkInterfaceRates(double ReceiveBytes, double SendBytes, double ReceivePackets, double SendPackets,
    double ReceiveErrors, double SendErrors, double ReceiveDiscards, double SendDiscards);

public sealed record NetworkInterfaceConfiguration(long MonotonicMilliseconds, IReadOnlyList<string> IPv4,
    IReadOnlyList<string> IPv6, IReadOnlyList<string> Gateways, IReadOnlyList<string> DnsServers, string? DnsSuffix, string? Status);

public sealed record NetworkAdapterSample(Guid Id, ulong Luid, uint Index, string Name, string Description, string Kind,
    bool IsHardware, bool IsFilter, bool IsUp, string State, ulong? ReceiveLinkBitsPerSecond, ulong? SendLinkBitsPerSecond,
    uint Mtu, string PhysicalAddress, NetworkInterfaceTotals Totals)
{
    public string Key => $"{Id:N}/{Luid:X16}";
    public NetworkInterfaceRates? Rates { get; init; }
    public NetworkInterfaceConfiguration? Configuration { get; init; }
}

public sealed record WindowsNetworkSample(long MonotonicMilliseconds, IReadOnlyList<NetworkAdapterSample> Adapters, string? Status)
{
    public static readonly WindowsNetworkSample Empty = new(0, [], "Waiting for native network interfaces.");
}

internal sealed class WindowsNetworkMonitor
{
    private Dictionary<string, NetworkAdapterSample> previous = [];
    private long previousAt;
    private long configurationAt = -10_000;
    private Dictionary<Guid, NetworkInterfaceConfiguration> configurations = [];
    private Task<Dictionary<Guid, NetworkInterfaceConfiguration>>? pending;
    private string? configurationError;

    internal WindowsNetworkSample Sample()
    {
        var now = Environment.TickCount64;
        if (pending is { IsCompleted: true })
        {
            try { configurations = pending.GetAwaiter().GetResult(); configurationError = null; }
            catch (Exception exception) when (exception is Win32Exception or InvalidOperationException or OverflowException)
            {
                configurationError = $"Network configuration unavailable: {exception.Message}";
                Trace.WriteLine(configurationError);
            }
            pending = null;
        }
        if (pending is null && now - configurationAt >= 10_000)
        {
            configurationAt = now;
            pending = Task.Run(ReadConfigurations);
        }
        var status = pending is { IsCompleted: false } && now - configurationAt > 10_000
            ? "Network configuration query is still pending; cached address details may be stale."
            : configurationError;
        try { return Project(now, WindowsNetworkReader.Read(), status); }
        catch (Exception exception) when (exception is Win32Exception or InvalidOperationException or OverflowException)
        {
            previous.Clear();
            var message = $"Native interface collection unavailable: {exception.Message}";
            Trace.WriteLine(message);
            return new(now, [], message);
        }
    }

    internal WindowsNetworkSample Project(long now, IReadOnlyList<NetworkAdapterSample> adapters, string? status = null)
    {
        adapters = adapters.Where(adapter => !adapter.IsFilter).ToArray();
        var seconds = (now - previousAt) / 1000.0;
        var samples = adapters.Select(adapter => adapter with
        {
            Rates = previous.TryGetValue(adapter.Key, out var before) ? CalculateRates(before, adapter, seconds) : null,
            Configuration = configurations.GetValueOrDefault(adapter.Id),
        }).ToArray();
        previous = adapters.ToDictionary(adapter => adapter.Key);
        previousAt = now;
        return new(now, samples, status);
    }

    internal static NetworkInterfaceRates? CalculateRates(NetworkAdapterSample before, NetworkAdapterSample current, double seconds)
    {
        if (before.Key != current.Key || seconds is <= 0 or > 3.5 || !double.IsFinite(seconds) ||
            before.State != current.State || before.ReceiveLinkBitsPerSecond != current.ReceiveLinkBitsPerSecond ||
            before.SendLinkBitsPerSecond != current.SendLinkBitsPerSecond) return null;
        var a = before.Totals;
        var b = current.Totals;
        if (b.ReceiveBytes < a.ReceiveBytes || b.SendBytes < a.SendBytes || b.ReceivePackets < a.ReceivePackets ||
            b.SendPackets < a.SendPackets || b.ReceiveErrors < a.ReceiveErrors || b.SendErrors < a.SendErrors ||
            b.ReceiveDiscards < a.ReceiveDiscards || b.SendDiscards < a.SendDiscards) return null;
        return new((b.ReceiveBytes - a.ReceiveBytes) / seconds, (b.SendBytes - a.SendBytes) / seconds,
            (b.ReceivePackets - a.ReceivePackets) / seconds, (b.SendPackets - a.SendPackets) / seconds,
            (b.ReceiveErrors - a.ReceiveErrors) / seconds, (b.SendErrors - a.SendErrors) / seconds,
            (b.ReceiveDiscards - a.ReceiveDiscards) / seconds, (b.SendDiscards - a.SendDiscards) / seconds);
    }

    private static Dictionary<Guid, NetworkInterfaceConfiguration> ReadConfigurations()
    {
        var result = new Dictionary<Guid, NetworkInterfaceConfiguration>();
        var interfaces = WindowsNetworkReader.Read().Where(adapter => !adapter.IsFilter).Select(adapter => adapter.Id).ToHashSet();
        foreach (var adapter in NetworkInterface.GetAllNetworkInterfaces())
        {
            if (!Guid.TryParse(adapter.Id, out var id) || !interfaces.Contains(id)) continue;
            try
            {
                var properties = adapter.GetIPProperties();
                string[] Addresses(AddressFamily family) => properties.UnicastAddresses
                    .Where(address => address.Address.AddressFamily == family)
                    .Select(address => $"{address.Address}/{address.PrefixLength}").ToArray();
                result[id] = new(Environment.TickCount64, Addresses(AddressFamily.InterNetwork), Addresses(AddressFamily.InterNetworkV6),
                    properties.GatewayAddresses.Select(address => address.Address.ToString()).ToArray(),
                    properties.DnsAddresses.Select(address => address.ToString()).ToArray(), properties.DnsSuffix, null);
            }
            catch (NetworkInformationException exception)
            {
                var message = $"Address configuration unavailable: {exception.Message}";
                Trace.WriteLine($"{adapter.Name}: {message}");
                result[id] = new(Environment.TickCount64, [], [], [], [], null, message);
            }
        }
        return result;
    }
}

internal static unsafe partial class WindowsNetworkReader
{
    internal static IReadOnlyList<NetworkAdapterSample> Read()
    {
        var error = GetIfTable2(out var table);
        if (error != 0) throw new Win32Exception((int)error);
        if (table == 0) throw new InvalidOperationException("Windows returned no interface table buffer.");
        try
        {
            var count = *(uint*)table;
            if (count > 8192) throw new InvalidOperationException("Windows returned an invalid interface count.");
            var first = (InterfaceRow*)((byte*)table + Marshal.OffsetOf<InterfaceTable>(nameof(InterfaceTable.First)).ToInt32());
            var result = new List<NetworkAdapterSample>((int)count);
            for (var index = 0; index < count; index++)
            {
                var row = first + index;
                var kind = row->Type switch { 6 => "Ethernet", 71 => "Wi-Fi", 24 => "Loopback", 131 => "Tunnel",
                    23 => "PPP", 243 or 244 => "Cellular", _ => $"Interface type {row->Type}" };
                var state = row->AdminStatus == 2 ? "Disabled" : row->OperStatus switch
                {
                    1 => "Up", 2 => row->MediaConnectState == 2 ? "Disconnected" : "Down", 3 => "Testing", 5 => "Dormant",
                    6 => "Not present", 7 => "Lower layer down", _ => "Unknown",
                };
                static ulong? Speed(ulong speed) => speed is > 0 and < ulong.MaxValue ? speed : null;
                var totals = new NetworkInterfaceTotals(row->InOctets, row->OutOctets, checked(row->InUcastPkts + row->InNUcastPkts),
                    checked(row->OutUcastPkts + row->OutNUcastPkts), row->InErrors, row->OutErrors, row->InDiscards, row->OutDiscards);
                var address = row->PhysicalAddressLength is > 0 and <= 32
                    ? string.Join(":", new ReadOnlySpan<byte>(row->PhysicalAddress, (int)row->PhysicalAddressLength).ToArray().Select(part => part.ToString("X2")))
                    : "Not reported";
                result.Add(new(row->InterfaceGuid, row->InterfaceLuid, row->InterfaceIndex, Text(row->Alias),
                    Text(row->Description), kind, (row->Flags & 1) != 0, (row->Flags & 2) != 0, row->OperStatus == 1,
                    state, Speed(row->ReceiveLinkSpeed), Speed(row->TransmitLinkSpeed), row->Mtu, address, totals));
            }
            return result;
        }
        finally { FreeMibTable(table); }
    }

    private static string Text(char* pointer)
    {
        var text = new ReadOnlySpan<char>(pointer, 257);
        var end = text.IndexOf('\0');
        return new string(end >= 0 ? text[..end] : text);
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct InterfaceTable { public uint Count; public InterfaceRow First; }

    [StructLayout(LayoutKind.Sequential)]
    internal struct InterfaceRow
    {
        public ulong InterfaceLuid;
        public uint InterfaceIndex;
        public Guid InterfaceGuid;
        public fixed char Alias[257];
        public fixed char Description[257];
        public uint PhysicalAddressLength;
        public fixed byte PhysicalAddress[32];
        public fixed byte PermanentPhysicalAddress[32];
        public uint Mtu, Type, TunnelType, MediaType, PhysicalMediumType, AccessType, DirectionType;
        public byte Flags;
        public uint OperStatus, AdminStatus, MediaConnectState;
        public Guid NetworkGuid;
        public uint ConnectionType;
        public ulong TransmitLinkSpeed, ReceiveLinkSpeed, InOctets, InUcastPkts, InNUcastPkts, InDiscards, InErrors, InUnknownProtos;
        public ulong InUcastOctets, InMulticastOctets, InBroadcastOctets, OutOctets, OutUcastPkts, OutNUcastPkts, OutDiscards, OutErrors;
        public ulong OutUcastOctets, OutMulticastOctets, OutBroadcastOctets, OutQLen;
    }

    [LibraryImport("iphlpapi.dll")]
    private static partial uint GetIfTable2(out nint table);
    [LibraryImport("iphlpapi.dll")]
    private static partial void FreeMibTable(nint table);
}
