using System.Diagnostics;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Runtime.InteropServices;

namespace ResponsivenessManager.Core.Collectors;

public sealed record GatewayPingSample(DateTime Time, string? Address, double? RoundTripMs, string Status)
{
    public double? ProbeTimeMs { get; init; }
    public double? MedianProbeMs { get; init; }
    public double? P95ProbeMs { get; init; }
    public int Timeouts { get; init; }
    public int Attempts { get; init; }
    [System.Text.Json.Serialization.JsonIgnore]
    public string? LatencyText => ProbeTimeMs?.ToString("0.00") ??
        (RoundTripMs is >= 0 and < 1 ? "<1" : RoundTripMs?.ToString("0.0"));
}

public sealed class GatewayPingCollector : IDisposable
{
    private static readonly TimeSpan GatewayRefreshInterval = TimeSpan.FromMinutes(1);
    private readonly CancellationTokenSource cancellation = new();
    private Task? worker;
    private GatewayPingSample latest = new(DateTime.Now, null, null, "Waiting for gateway probe.");
    private IPAddress? gateway;
    private uint? gatewayIndex;
    private long gatewayResolvedAt;
    private int addressesChanged;

    public GatewayPingSample Latest => Volatile.Read(ref latest);

    public void Start()
    {
        if (worker is not null) return;
        NetworkChange.NetworkAddressChanged += OnAddressChanged;
        worker = Task.Run(() => RunAsync(cancellation.Token));
    }

    private void OnAddressChanged(object? sender, EventArgs e) => Interlocked.Exchange(ref addressesChanged, 1);

    private async Task RunAsync(CancellationToken token)
    {
        using var ping = new Ping();
        var history = new Queue<(long Timestamp, GatewayPingSample Sample)>();
        string? previousAddress = null;
        try
        {
            while (!token.IsCancellationRequested)
            {
                GatewayPingSample sample;
                string? address = null;
                try
                {
                    address = FindGateway()?.ToString();
                    if (address is null)
                    {
                        sample = new(DateTime.Now, null, null, "No IPv4 gateway on the Windows-selected default interface.");
                    }
                    else
                    {
                        var started = Stopwatch.GetTimestamp();
                        var reply = await ping.SendPingAsync(IPAddress.Parse(address), TimeSpan.FromSeconds(1),
                            new byte[32], cancellationToken: token);
                        var elapsed = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
                        sample = FromReply(address, reply.Status, reply.RoundtripTime) with
                        {
                            ProbeTimeMs = reply.Status == IPStatus.Success ? elapsed : null,
                        };
                    }
                }
                catch (Exception exception) when (exception is PingException or NetworkInformationException or SocketException)
                {
                    Trace.WriteLine($"Gateway ping unavailable: {exception.Message}");
                    sample = new(DateTime.Now, address, null, $"Gateway probe failed: {exception.Message}");
                }
                if (address != previousAddress) history.Clear();
                previousAddress = address;
                var now = Stopwatch.GetTimestamp();
                if (address is not null) history.Enqueue((now, sample));
                while (history.TryPeek(out var oldest) && Stopwatch.GetElapsedTime(oldest.Timestamp, now).TotalSeconds >= 60)
                    history.Dequeue();
                sample = WithStatistics(sample, history.Select(item => item.Sample));
                Volatile.Write(ref latest, sample);
                await Task.Delay(TimeSpan.FromSeconds(1), token);
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
        }
    }

    internal static GatewayPingSample FromReply(string address, IPStatus status, long milliseconds) =>
        status == IPStatus.Success
            ? new(DateTime.Now, address, milliseconds, "ICMP echo reply. Windows reports whole milliseconds; 0 means less than 1 ms, not zero latency.")
            : new(DateTime.Now, address, null, $"ICMP: {status}. A router may filter or deprioritize probes; this does not prove an Internet outage.");

    internal static GatewayPingSample WithStatistics(GatewayPingSample latest, IEnumerable<GatewayPingSample> history)
    {
        var samples = history.ToArray();
        var times = samples.Where(sample => sample.ProbeTimeMs.HasValue)
            .Select(sample => sample.ProbeTimeMs!.Value).Order().ToArray();
        return latest with
        {
            Attempts = samples.Length,
            Timeouts = samples.Count(sample => sample.Status.StartsWith("ICMP: TimedOut.", StringComparison.Ordinal)),
            MedianProbeMs = times.Length == 0 ? null : (times[(times.Length - 1) / 2] + times[times.Length / 2]) / 2,
            P95ProbeMs = times.Length == 0 ? null : times[(int)Math.Ceiling(times.Length * 0.95) - 1],
        };
    }

    // Enumerating every adapter's IP properties costs ~7 ms; re-resolve only when the route or addresses change.
    private IPAddress? FindGateway()
    {
        var error = GetBestInterface(0, out var index);
        if (error == 1168) return null;
        if (error != 0) throw new NetworkInformationException((int)error);
        var now = Stopwatch.GetTimestamp();
        if (Interlocked.Exchange(ref addressesChanged, 0) == 0 && gatewayIndex == index &&
            Stopwatch.GetElapsedTime(gatewayResolvedAt, now) < GatewayRefreshInterval)
        {
            return gateway;
        }

        gateway = ResolveGateway(index);
        gatewayIndex = index;
        gatewayResolvedAt = now;
        return gateway;
    }

    private static IPAddress? ResolveGateway(uint index)
    {
        foreach (var adapter in NetworkInterface.GetAllNetworkInterfaces())
        {
            if (adapter.OperationalStatus != OperationalStatus.Up || !adapter.Supports(NetworkInterfaceComponent.IPv4))
                continue;
            var properties = adapter.GetIPProperties();
            if (properties.GetIPv4Properties()?.Index != index) continue;
            return properties.GatewayAddresses.Select(item => item.Address)
                .FirstOrDefault(address => address.AddressFamily == AddressFamily.InterNetwork && !address.Equals(IPAddress.Any));
        }
        return null;
    }

    [DllImport("iphlpapi.dll", ExactSpelling = true)]
    private static extern uint GetBestInterface(uint destinationAddress, out uint bestInterfaceIndex);

    public void Dispose()
    {
        NetworkChange.NetworkAddressChanged -= OnAddressChanged;
        cancellation.Cancel();
        worker?.GetAwaiter().GetResult();
        cancellation.Dispose();
    }
}
