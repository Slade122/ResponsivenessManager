using System.Net.NetworkInformation;
using ResponsivenessManager.Core.Collectors;

namespace ResponsivenessManager.Tests;

public sealed class GatewayPingTests
{
    [Fact]
    public void ProbeStatisticsPreserveFractionsAndExcludeFailedRepliesFromPercentiles()
    {
        var success = GatewayPingCollector.FromReply("192.0.2.1", IPStatus.Success, 0);
        var failed = GatewayPingCollector.FromReply("192.0.2.1", IPStatus.TimedOut, 0);
        var result = GatewayPingCollector.WithStatistics(success, [
            success with { ProbeTimeMs = 0.2 }, success with { ProbeTimeMs = 0.4 }, failed]);
        Assert.Equal(0.3, result.MedianProbeMs!.Value, 6);
        Assert.Equal(0.4, result.P95ProbeMs);
        Assert.Equal(1, result.Timeouts);
        Assert.Equal(3, result.Attempts);
        Assert.Equal(0.25.ToString("0.00"), (success with { ProbeTimeMs = 0.25 }).LatencyText);
    }

    [Fact]
    public void AllTimeoutsHaveNoLatencyStatistics()
    {
        var failed = GatewayPingCollector.FromReply("192.0.2.1", IPStatus.TimedOut, 0);
        var result = GatewayPingCollector.WithStatistics(failed, [failed]);
        Assert.Null(result.MedianProbeMs);
        Assert.Null(result.P95ProbeMs);
        Assert.Equal(1, result.Timeouts);
    }
    [Fact]
    public void SubMillisecondReplyRemainsAnAvailableZeroMillisecondReading()
    {
        var sample = GatewayPingCollector.FromReply("192.0.2.1", IPStatus.Success, 0);
        Assert.Equal(0d, sample.RoundTripMs);
        Assert.Equal("<1", sample.LatencyText);
        Assert.Equal("192.0.2.1", sample.Address);
    }

    [Theory]
    [InlineData(IPStatus.TimedOut)]
    [InlineData(IPStatus.DestinationHostUnreachable)]
    public void FailedProbeDoesNotReportZeroLatencyOrDeclareAnOutage(IPStatus status)
    {
        var sample = GatewayPingCollector.FromReply("192.0.2.1", status, 0);
        Assert.Null(sample.RoundTripMs);
        Assert.Null(sample.LatencyText);
        Assert.Contains(status.ToString(), sample.Status);
        Assert.Contains("does not prove an Internet outage", sample.Status);
    }
}
