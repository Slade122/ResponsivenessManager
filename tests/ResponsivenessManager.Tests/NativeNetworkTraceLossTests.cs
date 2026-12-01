using System.Text.Json;
using ResponsivenessManager.Core;
using ResponsivenessManager.Core.Collectors;
using ResponsivenessManager.Core.Improvements;

namespace ResponsivenessManager.Tests;

public sealed class NativeNetworkTraceLossTests
{
    [Fact]
    public void HistoricalCombinedLossRecoversWithoutErasingTotalsOrClaimingLosslessTraffic()
    {
        var tracker = new CombinedTraceLossTracker();
        var health = Health(40, 2, 3, 1);
        Assert.Equal(new(null, null), tracker.Observe(health));
        var telemetry = Native(tracker.Observe(health)) with { NetworkFlowLostEvents = 42 };
        var result = NetworkTelemetryHealth.Evaluate(telemetry);
        Assert.Equal("ACTIVE", result.Label);
        Assert.Contains("does not prove", result.NextStep);
        Assert.Contains("combined kernel/Present", result.NextStep);
        Assert.Equal(42UL, telemetry.NetworkFlowLostEvents);

        var changed = health with { Present = health.Present with { EventsLost = 7 } };
        var loss = tracker.Observe(changed);
        Assert.Equal(5, loss.NewEventsLost);
        var warning = NetworkTelemetryHealth.Evaluate(telemetry with { NetworkFlowTraceLoss = loss });
        Assert.Equal("WARN", warning.Label);
        Assert.Contains("combined kernel/Present", warning.Summary);
        Assert.Contains("cannot be attributed to network traffic", warning.NextStep);
        Assert.Contains("not dropped network packets", warning.NextStep);
        Assert.Equal("ACTIVE", NetworkTelemetryHealth.Evaluate(telemetry with
        {
            NetworkFlowTraceLoss = tracker.Observe(changed),
        }).Label);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void RealTimeBufferLossIsIndependentOfEventsLostAndCanRecover(bool kernel)
    {
        var tracker = new CombinedTraceLossTracker();
        var baseline = Health();
        tracker.Observe(baseline);
        var changed = kernel
            ? baseline with { Kernel = baseline.Kernel with { RealTimeBuffersLost = 2 } }
            : baseline with { Present = baseline.Present with { RealTimeBuffersLost = 2 } };
        var loss = tracker.Observe(changed);
        Assert.Equal(new(0, 2), loss);
        Assert.Equal("WARN", NetworkTelemetryHealth.Evaluate(Native(loss)).Label);
        Assert.Equal(new(0, 0), tracker.Observe(changed));
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void PresentOnlyLossIsASharedTraceWarningNotNetworkLost(bool bufferLoss, bool flowAvailable)
    {
        var tracker = new CombinedTraceLossTracker();
        tracker.Observe(Health());
        var loss = tracker.Observe(bufferLoss ? Health(presentBuffers: 1) : Health(presentEvents: 1));
        var result = NetworkTelemetryHealth.Evaluate(Native(loss) with { NetworkFlowAvailable = flowAvailable });
        Assert.Equal("WARN", result.Label);
        Assert.Contains("network impact is unknown", result.Summary);
        Assert.Contains("cannot be attributed to network traffic or a particular delayed I/O window", result.NextStep);
        Assert.Contains("completeness remains unverified", result.NextStep);
    }

    [Theory]
    [InlineData(1L, null)]
    [InlineData(null, 1L)]
    public void KnownCombinedLossWarnsEvenWhenTheOtherCounterIsUnknown(long? events, long? buffers)
    {
        var result = NetworkTelemetryHealth.Evaluate(Native(new(events, buffers)));
        Assert.Equal("WARN", result.Label);
        Assert.Contains("network impact is unknown", result.Summary);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ZeroPollDeltaIsNotProofOfDelayedIoCompletenessOrAvailability(bool flowAvailable)
    {
        var result = NetworkTelemetryHealth.Evaluate(Native(new(0, 0)) with
        {
            NetworkFlowAvailable = flowAvailable,
            NetworkFlowWindowSeconds = flowAvailable ? 1 : null,
            NetworkFlowStatus = "Waiting for a full healthy kernel I/O second.",
        });
        Assert.Equal(flowAvailable ? "ACTIVE" : "OFF", result.Label);
        if (flowAvailable)
        {
            Assert.Contains("completeness is unverified", result.Summary);
            Assert.Contains("does not prove the delayed traffic window is lossless", result.NextStep);
        }
        else
        {
            Assert.Contains("Waiting for a full healthy kernel I/O second", result.NextStep);
        }
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    public void MissingStatisticsOrDeadConsumersRequireANewBaseline(int failure)
    {
        var tracker = new CombinedTraceLossTracker();
        var good = Health(40, 2);
        tracker.Observe(good);
        Assert.Equal(new(0, 0), tracker.Observe(good));
        var bad = failure switch
        {
            0 => null,
            1 => good with { Kernel = good.Kernel with { Error = 5 } },
            2 => good with { Present = good.Present with { Error = 5 } },
            3 => good with { KernelConsumerAlive = false },
            _ => good with { PresentConsumerAlive = false },
        };
        Assert.Equal(new(null, null), tracker.Observe(bad));
        Assert.Equal(new(null, null), tracker.Observe(good));
        Assert.Equal(new(0, 0), tracker.Observe(good));
    }

    [Fact]
    public void CounterDecreaseCannotBeHiddenByAnIncreaseInTheOtherSession()
    {
        var tracker = new CombinedTraceLossTracker();
        tracker.Observe(Health(40, 2, 10, 2));
        var replaced = Health(0, 42, 0, 12);
        Assert.Equal(new(null, null), tracker.Observe(replaced));
        Assert.Equal(new(0, 0), tracker.Observe(replaced));
        tracker.Observe(Health(uint.MaxValue, 42, uint.MaxValue, 12));
        Assert.Equal(new(null, null), tracker.Observe(replaced)); // wrap is also unknown
    }

    [Theory]
    [InlineData(null, null)]
    [InlineData(null, 0L)]
    [InlineData(0L, null)]
    public void UnknownNativeLossIsNotActiveOrHistoricalLost(long? events, long? buffers)
    {
        var result = NetworkTelemetryHealth.Evaluate(Native(new(events, buffers)));
        Assert.Equal("OFF", result.Label);
        Assert.Contains("unknown", result.Summary);
    }

    [Fact]
    public void OldNativePayloadDoesNotMislabelHistoricalCombinedLossAsNetworkLoss()
    {
        var result = NetworkTelemetryHealth.Evaluate(Native(null));
        Assert.Equal("OFF", result.Label);
        Assert.Contains("unknown", result.Summary);
        Assert.Contains("Historical combined-session totals", result.NextStep);
    }

    [Fact]
    public void RecoveryDoesNotOverrideStaleTrafficOrPermissionFailure()
    {
        var stale = Native(new(0, 0)) with
        {
            NetworkFlowAvailable = false,
            NetworkFlowWindowSeconds = null,
            NetworkFlowStatus = "Kernel I/O event-time window is stale or unavailable.",
        };
        var result = NetworkTelemetryHealth.Evaluate(stale);
        Assert.Equal("OFF", result.Label);
        Assert.Contains("stale", result.NextStep);
        var denied = NetworkTelemetryHealth.Evaluate(stale with { NetworkFlowStatus = "Access is denied." });
        Assert.Equal("ADMIN", denied.Label);
        Assert.Contains("Responsiveness Manager", denied.NextStep);
        Assert.Equal("OFF", NetworkTelemetryHealth.Evaluate(null).Label);
    }

    [Fact]
    public void LegacyOverlayStillUsesItsOwnCumulativeLossSemantics()
    {
        var legacy = OverlayPipeClient.Parse("""
            {"networkFlowAvailable":true,"networkFlowLostEvents":12,"networkFlowStatus":"Tracking foreground-app network flows"}
            """)!;
        Assert.Null(legacy.Source);
        Assert.Null(legacy.NetworkFlowTraceLoss);
        var result = NetworkTelemetryHealth.Evaluate(legacy);
        Assert.Equal("LOST", result.Label);
        Assert.Contains("12", result.Summary);
        Assert.Equal("ACTIVE", NetworkTelemetryHealth.Evaluate(legacy with { NetworkFlowLostEvents = 0 }).Label);
    }

    [Theory]
    [InlineData(null, null)]
    [InlineData(0L, 0L)]
    [InlineData(2L, 1L)]
    public void NativeExportAndJsonRoundTripPreserveHistoricalTotalsAndNullableWindow(long? events, long? buffers)
    {
        var source = Native(new(events, buffers));
        var snapshot = new MonitorSnapshot(DateTime.Now, null, source, 0, [], [], [], 0,
            new(Severity.Good, 0, "", "", []), new(false, true, null, 0, 42, 0, 0));
        var export = SystemTelemetryPublisher.Project(snapshot);
        var json = JsonSerializer.Serialize(export, OverlayJsonContext.Default.OverlayTelemetry);
        var restored = OverlayPipeClient.Parse(json)!;
        Assert.Equal(42UL, restored.NetworkFlowLostEvents);
        Assert.Equal(source.NetworkFlowTraceLoss, restored.NetworkFlowTraceLoss);
        // Existing consumers can still read their original scalar field and ignore the added object.
        using var document = JsonDocument.Parse(json);
        Assert.Equal(42UL, document.RootElement.GetProperty("networkFlowLostEvents").GetUInt64());
        Assert.Equal(1, restored.ProtocolVersion);
    }

    [Theory]
    [InlineData(0L, 1L)]
    [InlineData(1L, 0L)]
    [InlineData(null, null)]
    [InlineData(0L, null)]
    public void IoDeliveryDiscardsLossOrUnknownEpochBeforePublishingNewDelayedSeconds(long? events, long? buffers)
    {
        const long s = TimeSpan.TicksPerSecond;
        using var collector = new KernelTraceCollector();
        KernelWindow Window(CombinedTraceLossWindow loss) => new()
        {
            TraceHealth = Health(),
            TraceStatusAvailable = true,
            NewEventsLost = 0,
            EventsLost = 42,
            NetworkFlowTraceLoss = loss,
        };
        collector.FinishIoWindows(Window(new(0, 0)), 0);
        collector.OnNetwork(42, 100, null, null, true, s + 1);
        var lost = Window(new(events, buffers));
        collector.FinishIoWindows(lost, 4 * s);
        Assert.NotNull(lost.IoDeliveryIssue);
        Assert.Empty(lost.IoSnapshots);
        var recovering = Window(new(0, 0));
        collector.FinishIoWindows(recovering, 5 * s);
        Assert.NotNull(recovering.IoDeliveryIssue);
        collector.OnNetwork(42, 50, null, null, true, 6 * s + 1);
        collector.OnNetwork(42, 0, null, null, true, 7 * s); // consumer progress beyond that second
        var recovered = Window(new(0, 0));
        collector.FinishIoWindows(recovered, 10 * s);
        Assert.Null(recovered.IoDeliveryIssue);
        Assert.NotEmpty(recovered.IoSnapshots);
        Assert.Equal(50, recovered.IoSnapshots.Sum(item => item.Window.Network.GetValueOrDefault(42)?.Received ?? 0));
        Assert.Equal(42, recovered.EventsLost);
    }

    private static OverlayTelemetry Native(CombinedTraceLossWindow? loss) => new()
    {
        Source = SystemTelemetryCollector.NativeSource,
        NetworkFlowAvailable = true,
        NetworkFlowWindowSeconds = 1,
        NetworkFlowLostEvents = 42,
        NetworkFlowTraceLoss = loss,
    };

    private static TraceHealth Health(uint kernelEvents = 0, uint presentEvents = 0,
        uint kernelBuffers = 0, uint presentBuffers = 0) =>
        new(new(kernelEvents, 100, 50, kernelBuffers, null),
            new(presentEvents, 100, 50, presentBuffers, null), 0, 0, 0, true, true);
}
