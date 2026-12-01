using ResponsivenessManager.Core;
using ResponsivenessManager.Core.Analysis;
using ResponsivenessManager.Core.Collectors;
using System.Reflection;

namespace ResponsivenessManager.Tests;

public sealed class SystemEventLogTests
{
    private static readonly DateTime Now = new(2026, 10, 27, 12, 0, 0, DateTimeKind.Local);

    [Fact]
    public void StorageResetIsAResponsivenessEventNamedForItsDriver()
    {
        var item = SystemEventLogCollector.Parse(EventXml("stornvme", 129, 3, "System", "<Data>\\Device\\RaidPort0</Data>"));

        Assert.NotNull(item);
        Assert.Equal(SystemEventArea.Storage, item.Area);
        Assert.Equal(SystemEventWeight.Significant, item.Weight);
        Assert.True(item.Responsiveness);
        Assert.Equal("stornvme", item.Subject);
        Assert.Equal("Storage controller reset a stuck request: stornvme", item.Title);
    }

    [Theory]
    [InlineData("Microsoft-Windows-DistributedCOM", 10016, "System")]
    [InlineData("VBScriptDeprecationAlert", 4096, "Application")]
    [InlineData("MsiInstaller", 11706, "Application")]
    public void RoutineChatterIsNoise(string provider, int id, string log)
    {
        var item = SystemEventLogCollector.Parse(EventXml(provider, id, 3, log, "<Data>x</Data>"));

        Assert.NotNull(item);
        Assert.Equal(SystemEventWeight.Noise, item.Weight);
    }

    [Fact]
    public void AppCrashesGroupByAppAndKeepTheFaultingModule()
    {
        var item = SystemEventLogCollector.Parse(EventXml("Application Error", 1000, 2, "Application",
            "<Data>game.exe</Data><Data>1.0</Data><Data>0</Data><Data>overlay64.dll</Data>"));

        Assert.NotNull(item);
        Assert.Equal(SystemEventArea.Applications, item.Area);
        Assert.Equal("game.exe", item.Subject);
        Assert.Equal("faulting module overlay64.dll", item.Detail);
        Assert.Equal("Application Error|1000|game.exe", item.SignatureKey);
    }

    [Fact]
    public void BootTimingFeedsHistoryButOnlyFlaggedBootsAreHealthEntries()
    {
        var normal = SystemEventLogCollector.ParseWithBoot(EventXml("Microsoft-Windows-Diagnostics-Performance", 100, 3, SystemEventLogCollector.DiagnosticsLog,
            """<Data Name="BootTime">31640</Data><Data Name="MainPathBootTime">16540</Data><Data Name="BootIsDegradation">false</Data>"""));
        var degraded = SystemEventLogCollector.ParseWithBoot(EventXml("Microsoft-Windows-Diagnostics-Performance", 100, 3, SystemEventLogCollector.DiagnosticsLog,
            """<Data Name="BootTime">90000</Data><Data Name="BootIsDegradation">true</Data>"""));

        Assert.Null(normal.Event);
        Assert.Equal(31640, normal.Boot!.Milliseconds);
        Assert.Equal(16540, normal.Boot.MainPathMilliseconds);
        Assert.False(normal.Boot.Degraded);
        Assert.NotNull(degraded.Event);
        Assert.True(degraded.Boot!.Degraded);
        Assert.Equal("90.0 s total", degraded.Event.Detail);
    }

    [Fact]
    public void UnknownInformationalEntriesAreIgnoredButUnknownErrorsAreKeptAsMinor()
    {
        Assert.Null(SystemEventLogCollector.Parse(EventXml("Some-Vendor", 5, 4, "Application", "")));
        var error = SystemEventLogCollector.Parse(EventXml("Some-Vendor", 5, 2, "Application", ""));

        Assert.NotNull(error);
        Assert.Equal(SystemEventArea.Other, error.Area);
        Assert.Equal(SystemEventWeight.Minor, error.Weight);
    }

    [Fact]
    public void RecentCriticalEventMakesItsAreaAProblemAndNoiseStaysOutOfAreas()
    {
        var summary = Summary(
            Event("Microsoft-Windows-DistributedCOM", 10016, Now.AddHours(-1)),
            Event("Microsoft-Windows-Kernel-Power", 41, Now.AddHours(-3)),
            Event("Microsoft-Windows-DNS-Client", 1014, Now.AddDays(-3)));

        Assert.Equal(Severity.Problem, summary.Severity);
        Assert.Equal(SystemEventArea.Power, summary.Areas[0].Area);
        Assert.Equal(Severity.Problem, summary.Areas[0].Severity);
        Assert.DoesNotContain(summary.Areas, area => area.Signatures.Any(signature => signature.Weight == SystemEventWeight.Noise));
        Assert.StartsWith("Worth a look: PC restarted without shutting down cleanly", summary.Headline);
    }

    [Fact]
    public void OnlyNoiseDoesNotClaimAllWindowsLogsAreClean()
    {
        var summary = Summary(Event("Microsoft-Windows-DistributedCOM", 10016, Now.AddHours(-1)), Event("VBScriptDeprecationAlert", 4096, Now.AddHours(-2)));

        Assert.Equal(Severity.Good, summary.Severity);
        Assert.Empty(summary.Areas);
        Assert.Contains("No notable entries in collected logs", summary.Headline);
        Assert.Contains("2 routine entries", summary.Headline);
    }

    [Fact]
    public void HeadlineLabelsRollingDayCountsRatherThanCalendarToday()
    {
        var summary = Summary(Event("stornvme", 129, Now.AddHours(-20)));

        Assert.Contains("1 in 24 h", summary.Headline);
        Assert.DoesNotContain("today", summary.Headline);
    }

    [Fact]
    public void StartupSummaryDoesNotClaimAppCrashesAreAbsent()
    {
        var summary = Summary(Event("Application Error", 1000, Now.AddHours(-1)));

        Assert.Contains("no unexpected-shutdown entries in collected logs", summary.BootText());
        Assert.DoesNotContain("no crashes", summary.BootText());
    }

    [Fact]
    public void SnapshotRemovesAllExpiredEventsAndTheirKeys()
    {
        using var collector = new SystemEventLogCollector();
        const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
        var type = typeof(SystemEventLogCollector);
        var events = (List<SystemLogEvent>)type.GetField("events", flags)!.GetValue(collector)!;
        var keys = (HashSet<string>)type.GetField("keys", flags)!.GetValue(collector)!;
        var expired = Event("stornvme", 129, DateTime.Now.AddDays(-8));
        events.Add(expired);
        keys.Add($"{expired.Log}:{expired.RecordId}");
        type.GetField("loaded", flags)!.SetValue(collector, true);
        type.GetField("dirty", flags)!.SetValue(collector, true);

        Assert.Empty(collector.Snapshot().Events);
        Assert.Empty(keys);
    }

    [Fact]
    public void LiveLogFailureImmediatelyInvalidatesCachedStatus()
    {
        using var collector = new SystemEventLogCollector();
        const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
        var type = typeof(SystemEventLogCollector);
        type.GetField("loaded", flags)!.SetValue(collector, true);
        type.GetField("dirty", flags)!.SetValue(collector, true);
        Assert.Null(collector.Snapshot().Status);

        var recordFailure = type.GetMethod("RecordFailure", flags)!;
        recordFailure.Invoke(collector, ["System", new InvalidOperationException("watcher stopped")]);
        recordFailure.Invoke(collector, ["System", new InvalidOperationException("watcher stopped")]);

        Assert.Equal("System (live updates): watcher stopped", collector.Snapshot().Status);
    }

    [Fact]
    public void EventRetentionLimitReportsIncompleteHistory()
    {
        using var collector = new SystemEventLogCollector();
        const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
        var type = typeof(SystemEventLogCollector);
        var events = (List<SystemLogEvent>)type.GetField("events", flags)!.GetValue(collector)!;
        var item = Event("stornvme", 129, DateTime.Now.AddHours(-1));
        events.AddRange(Enumerable.Repeat(item, 20001));
        type.GetMethod("Trim", flags)!.Invoke(collector, null);
        type.GetField("loaded", flags)!.SetValue(collector, true);
        type.GetField("dirty", flags)!.SetValue(collector, true);

        var snapshot = collector.Snapshot();
        Assert.Equal(20000, snapshot.Events.Count);
        Assert.Contains("history limited", snapshot.Status);
    }

    [Fact]
    public void FreshStallEventBecomesALiveFinding()
    {
        var findings = new List<Finding>();
        VerdictEngine.AddSystemEventFindings(findings, Summary(Event("stornvme", 129, Now.AddSeconds(-30))), Now);

        var finding = Assert.Single(findings);
        Assert.Equal(Severity.Warning, finding.Severity);
        Assert.StartsWith("Windows recently logged: Storage controller reset a stuck request", finding.Title);
    }

    [Fact]
    public void SignificantRecentEventCanLeadWithoutAResponseSample()
    {
        var events = Summary(Event("disk", 153, DateTime.Now.AddSeconds(-30)));
        var verdict = VerdictEngine.Evaluate(new(null, null, null, 0, null, [], []) { SystemEvents = events });
        Assert.Contains("Disk I/O had to be retried", verdict.Headline);
        Assert.Equal(Severity.Warning, verdict.Severity);
    }

    private static SystemEventSummary Summary(params SystemLogEvent[] events) =>
        new(true, null, SystemEventLogCollector.WindowDays, events.OrderBy(item => item.Time).ToArray(), [], Now);

    private static long nextRecord;

    private static SystemLogEvent Event(string provider, int id, DateTime time) =>
        SystemEventCatalog.Classify("System", provider, id, provider == "Microsoft-Windows-Kernel-Power" ? 1 : 3, time, ++nextRecord,
            new SystemEventFields(["value"], null))!;

    private static string EventXml(string provider, int id, int level, string channel, string data) => $"""
        <Event xmlns="http://schemas.microsoft.com/win/2004/08/events/event">
          <System><Provider Name="{provider}" /><EventID>{id}</EventID><Level>{level}</Level>
            <TimeCreated SystemTime="2026-10-27T10:00:00.0000000Z" /><EventRecordID>77</EventRecordID><Channel>{channel}</Channel></System>
          <EventData>{data}</EventData>
        </Event>
        """;
}
