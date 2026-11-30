using System.Buffers.Binary;
using System.Runtime.InteropServices;
using System.Text.Json;
using Microsoft.Diagnostics.Tracing.Session;
using ResponsivenessManager.Core;
using ResponsivenessManager.Core.Collectors;
using ResponsivenessManager.Core.Recording;

namespace ResponsivenessManager.Tests;

public sealed class TraceSessionStatisticsTests
{
    [Fact]
    public async Task StoppingOwnedSessionPreservesOtherSessionAndProfilingInterval()
    {
        var targetName = $"RM-Test-{Guid.NewGuid():N}";
        var otherName = $"RM-Test-{Guid.NewGuid():N}";
        using var target = new TraceEventSession(targetName, TraceEventSessionOptions.NoRestartOnCreate) { StopOnDispose = false };
        using var other = new TraceEventSession(otherName, TraceEventSessionOptions.NoRestartOnCreate) { StopOnDispose = false };
        try
        {
            target.EnableProvider(Guid.NewGuid());
            other.EnableProvider(Guid.NewGuid());
            var processing = Task.Run(() => target.Source.Process());
            await Task.Delay(100);
            Assert.False(processing.IsCompleted);
            Assert.Equal(0, NtQueryIntervalProfile(0, out var before));
            Assert.True(TraceSessionControl.Stop(targetName));
            await processing.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.False(TraceSessionControl.Stop(targetName));
            Assert.Equal(0, NtQueryIntervalProfile(0, out var after));
            Assert.Equal(before, after);
            var names = TraceEventSession.GetActiveSessionNames().ToHashSet(StringComparer.Ordinal);
            Assert.DoesNotContain(targetName, names);
            Assert.Contains(otherName, names);
        }
        finally
        {
            TraceSessionControl.Stop(targetName);
            TraceSessionControl.Stop(otherName);
        }
    }

    [DllImport("ntdll.dll")]
    private static extern int NtQueryIntervalProfile(int source, out uint interval);

    [Fact]
    public void ReadsEtwLossAndBufferCountersFromProperties()
    {
        var properties = new byte[120];
        BinaryPrimitives.WriteUInt32LittleEndian(properties.AsSpan(80), 1024);
        BinaryPrimitives.WriteUInt32LittleEndian(properties.AsSpan(84), 12);
        BinaryPrimitives.WriteUInt32LittleEndian(properties.AsSpan(88), 4_000_000_000);
        BinaryPrimitives.WriteUInt32LittleEndian(properties.AsSpan(100), 17);
        var result = TraceSessionStatisticsReader.Parse(properties);
        Assert.Equal(new TraceSessionStatistics(4_000_000_000, 1024, 12, 17, null), result);
    }

    [Fact]
    public void LossDeltaHandlesFirstSampleFailureAndCounterWrap()
    {
        uint? previous = null;
        var stats = new TraceSessionStatistics(uint.MaxValue - 1, 100, 50, 0, null);
        Assert.Null(KernelTraceCollector.LossDelta(stats, ref previous));
        Assert.Null(KernelTraceCollector.LossDelta(stats with { Error = 5 }, ref previous));
        Assert.Equal(3, KernelTraceCollector.LossDelta(stats with { EventsLost = 1 }, ref previous));
        Assert.Equal(0, KernelTraceCollector.LossDelta(stats with { EventsLost = 1 }, ref previous));
    }

    [Fact]
    public void WindowLossRecoversAfterEarlierLoss()
    {
        long? previous = null;
        Assert.Null(KernelTraceCollector.WindowLoss(40, ref previous));
        Assert.Equal(0, KernelTraceCollector.WindowLoss(40, ref previous));
        Assert.Equal(5, KernelTraceCollector.WindowLoss(45, ref previous));
        Assert.Equal(0, KernelTraceCollector.WindowLoss(45, ref previous));
        Assert.Null(KernelTraceCollector.WindowLoss(2, ref previous));

        previous = null;
        Assert.Equal(0, KernelTraceCollector.WindowLoss(0, ref previous));
    }

    [Fact]
    public void FilterLossAndConsumerFailureAreIndependentOfKernelHealth()
    {
        var stats = new TraceSessionStatistics(0, 2048, 2000, 0, null);
        Assert.True(KernelTraceCollector.FilterIsReliable(true, stats, true, false));
        Assert.False(KernelTraceCollector.FilterIsReliable(false, stats, true, false));
        Assert.False(KernelTraceCollector.FilterIsReliable(true, null, true, false));
        Assert.False(KernelTraceCollector.FilterIsReliable(true, stats with { Error = 5 }, true, false));
        Assert.False(KernelTraceCollector.FilterIsReliable(true, stats with { EventsLost = 1 }, true, false));
        Assert.False(KernelTraceCollector.FilterIsReliable(true, stats with { RealTimeBuffersLost = 1 }, true, false));
        Assert.False(KernelTraceCollector.FilterIsReliable(true, stats, false, false));
        Assert.False(KernelTraceCollector.FilterIsReliable(true, stats, true, true));
    }

    [Fact]
    public void FilterRecoveryNameIncludesVerifiableOwnerLifetime()
    {
        var name = SchedulerTraceRecovery.SessionName(FilterTraceSession.SessionPrefix, 123, 1234567, Guid.NewGuid());
        Assert.True(SchedulerTraceRecovery.TryReadOwner(FilterTraceSession.SessionPrefix, name, out var owner, out var created));
        Assert.Equal(123, owner);
        Assert.Equal(1234567, created);
        Assert.False(SchedulerTraceRecovery.TryReadOwner(name, out _, out _));
    }

    [Fact]
    public void RecordingPreservesSessionSpecificTraceHealth()
    {
        var health = new TraceHealth(new(10, 1024, 2, 1, null), new(3, 256, 200, 0, null),
            9, 0, 2700, true, true);
        var snapshot = new MonitorSnapshot(DateTime.Now, null, null, 0, [], [], [], 0,
            new(Severity.Good, 0, "", "", []),
            new CollectorStatus(false, true, null, 0, 13, 0, 0) { TraceHealth = health });
        var evidence = RecordingEvidence.From(snapshot);
        Assert.Equal(health, evidence.TraceHealth);
        var restored = JsonSerializer.Deserialize<RecordingEvidence>(JsonSerializer.Serialize(evidence));
        Assert.Equal(health, restored!.TraceHealth);
    }
}
