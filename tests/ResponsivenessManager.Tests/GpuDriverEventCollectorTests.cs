using ResponsivenessManager.Core.Collectors;

namespace ResponsivenessManager.Tests;

public sealed class GpuDriverEventCollectorTests
{
    [Fact]
    public void DisplayRecoveryIsADriverReset()
    {
        var item = GpuDriverEventCollector.Parse("""
            <Event xmlns="http://schemas.microsoft.com/win/2004/08/events/event">
              <System><Provider Name="Display" /><EventID Qualifiers="0">4101</EventID><Level>3</Level>
                <TimeCreated SystemTime="2026-10-27T22:03:00.0000000Z" /><EventRecordID>1024</EventRecordID><Channel>System</Channel></System>
              <EventData><Data>nvlddmkm</Data><Data></Data></EventData>
            </Event>
            """);

        Assert.NotNull(item);
        Assert.Equal(GpuDriverEventKind.DriverReset, item.Kind);
        Assert.Equal("Display", item.Source);
        Assert.Equal(4101, item.EventId);
        Assert.Equal(new DateTime(2026, 10, 27, 22, 3, 0, DateTimeKind.Utc).ToLocalTime(), item.Time);
        Assert.Null(item.Xid);
        Assert.Contains("GPU driver reset (Display 4101)", item.Describe());
    }

    [Theory]
    [InlineData("Xid (PCI:0000:01:00): 13, Graphics Exception: ESR", 13)]
    [InlineData("Xid 31, GPU memory page fault", 31)]
    [InlineData("Xid: 79, GPU has fallen off the bus", 79)]
    public void NvidiaExceptionExtractsXidAfterOptionalPciAddress(string message, int expectedXid)
    {
        var item = GpuDriverEventCollector.Parse(EventXml("nvlddmkm", 13, 2,
            $"<Data>\\Device\\Video3</Data><Data>{message}</Data><Binary>00000000</Binary>"));

        Assert.NotNull(item);
        Assert.Equal(GpuDriverEventKind.GraphicsException, item.Kind);
        Assert.Equal(expectedXid, item.Xid);
        Assert.Contains($"NVIDIA Xid {expectedXid}", item.Describe());
        Assert.Contains("Video3", item.Text);
    }

    [Fact]
    public void NvidiaExceptionWithoutXidDoesNotTreatEventIdAsXid()
    {
        var item = GpuDriverEventCollector.Parse(EventXml("nvlddmkm", 13, 2,
            "<Data>\\Device\\Video3</Data><Data>Graphics Exception: ESR 0x504648=0x80000000</Data>"));

        Assert.NotNull(item);
        Assert.Equal(GpuDriverEventKind.GraphicsException, item.Kind);
        Assert.Null(item.Xid);
    }

    [Fact]
    public void NamedXidIsParsedAndTextIsBoundedToOneLine()
    {
        var item = GpuDriverEventCollector.Parse(EventXml("nvlddmkm", 14, 2,
            $"<Data Name=\"Xid\">109</Data><Data>\n\t{new string('x', 240)}</Data>"));

        Assert.NotNull(item);
        Assert.Equal(109, item.Xid);
        Assert.Equal(GpuDriverEventKind.GraphicsException, item.Kind);
        Assert.Equal(200, item.Text.Length);
        Assert.DoesNotContain("\n", item.Text);
        Assert.DoesNotContain("\t", item.Text);
        Assert.Contains("context switch timeout", item.Describe());
    }

    [Fact]
    public void WindowsErrorReportingLiveKernelEventExtractsP1NotOtherParameters()
    {
        var item = GpuDriverEventCollector.Parse("""
            <Event xmlns="http://schemas.microsoft.com/win/2004/08/events/event">
              <System><Provider Name="Windows Error Reporting" /><EventID Qualifiers="0">1001</EventID><Level>4</Level>
                <TimeCreated SystemTime="2026-10-27T22:03:00.0000000Z" /><Channel>Application</Channel></System>
              <EventData>
                <Data Name="Bucket">0</Data><Data Name="BucketType">0</Data><Data Name="EventName">LiveKernelEvent</Data>
                <Data Name="Response">Not available</Data><Data Name="CabId">0</Data>
                <Data Name="P1">141</Data><Data Name="P2">ffff980000001000</Data><Data Name="P3">fffff80600001000</Data>
                <Data Name="P4">0</Data><Data Name="P5">0</Data><Data Name="P6">10_0_26200</Data>
              </EventData>
            </Event>
            """);

        Assert.NotNull(item);
        Assert.Equal(GpuDriverEventKind.LiveKernelEvent, item.Kind);
        Assert.Equal("141", item.Code);
        Assert.Null(item.Xid);
        Assert.Contains("LiveKernelEvent 141 (video engine timeout)", item.Describe());
    }

    [Theory]
    [InlineData("117", "TDR")]
    [InlineData("0x1A8", "display driver timeout")]
    [InlineData("1b8", "GPU error/hang")]
    public void LiveKernelCodesHaveBriefDescriptions(string code, string description)
    {
        var item = GpuDriverEventCollector.Parse(EventXml("Windows Error Reporting", 1001, 4,
            $"<Data Name=\"EventName\">LiveKernelEvent</Data><Data Name=\"P1\">{code}</Data>"));

        Assert.NotNull(item);
        Assert.Contains(description, item.Describe());
    }

    [Theory]
    [InlineData("nvlddmkm", 153, 4, GpuDriverEventKind.DriverReset)]
    [InlineData("nvlddmkm", 14, 2, GpuDriverEventKind.DriverError)]
    [InlineData("nvlddmkm", 99, 1, GpuDriverEventKind.DriverError)]
    [InlineData("nvlddmkm", 99, 3, GpuDriverEventKind.DriverError)]
    [InlineData("Microsoft-Windows-DxgKrnl", 200, 2, GpuDriverEventKind.DriverError)]
    public void RecognizedFailuresAreClassified(string provider, int eventId, int level, GpuDriverEventKind expectedKind)
    {
        var item = GpuDriverEventCollector.Parse(EventXml(provider, eventId, level, "<Data>Driver failure</Data>"));

        Assert.NotNull(item);
        Assert.Equal(expectedKind, item.Kind);
    }

    [Theory]
    [InlineData("Microsoft-Windows-Kernel-Power", 41, 1, "")]
    [InlineData("nvlddmkm", 99, 4, "")]
    [InlineData("Microsoft-Windows-DxgKrnl", 200, 4, "")]
    [InlineData("Display", 99, 2, "")]
    [InlineData("Windows Error Reporting", 1001, 4, "<Data Name=\"EventName\">APPCRASH</Data><Data Name=\"P1\">141</Data>")]
    public void UnrelatedEventsAreIgnored(string provider, int eventId, int level, string data)
    {
        Assert.Null(GpuDriverEventCollector.Parse(EventXml(provider, eventId, level, data)));
    }

    [Theory]
    [InlineData("not XML")]
    [InlineData("<Event />")]
    public void InvalidXmlIsIgnored(string xml)
    {
        Assert.Null(GpuDriverEventCollector.Parse(xml));
    }

    [Fact]
    public void SummaryCountsFailuresFiltersTimeAndDescribesLatestEvent()
    {
        var time = new DateTime(2026, 10, 27, 17, 3, 0);
        var latest = new GpuDriverEvent(time, GpuDriverEventKind.DriverReset, "Display", 4101, null, null, "recovered");
        var summary = new GpuDriverEventSummary(true, null, 30,
        [
            latest,
            new(time.AddHours(-2), GpuDriverEventKind.GraphicsException, "nvlddmkm", 13, 13, null, "exception"),
            new(time.AddHours(-1), GpuDriverEventKind.GraphicsException, "nvlddmkm", 13, 31, null, "page fault"),
        ]);

        Assert.Equal(1, summary.Resets);
        Assert.Equal(2, summary.Exceptions);
        Assert.Equal(latest, Assert.Single(summary.Since(time.AddMinutes(-30))));
        Assert.Contains("Xid 13 ×1, 31 ×1", summary.Breakdown());
        Assert.Contains($"Latest: {latest.Describe()}", summary.Breakdown());
        Assert.Equal("No GPU driver resets or errors in the last 30 days.", new GpuDriverEventSummary(true, null, 30, []).Breakdown());
        Assert.Equal("Access denied", GpuDriverEventSummary.Unavailable("Access denied").Breakdown());
    }

    [Fact]
    public void LiveSystemAndApplicationLogsAreReadableWithoutElevation()
    {
        using var collector = new GpuDriverEventCollector();
        collector.Start();
        collector.Start();
        var summary = collector.Snapshot();

        Assert.True(summary.Available, summary.Status);
        Assert.Null(summary.Status);
        Assert.Equal(30, summary.WindowDays);
        Assert.InRange(summary.Events.Count, 0, 500);
        Assert.Equal(summary.Events.OrderBy(item => item.Time), summary.Events);
        Assert.All(summary.Events, item => Assert.True(item.Time >= DateTime.Now.AddDays(-30)));
    }

    private static string EventXml(string provider, int eventId, int level, string data) => $$"""
        <Event xmlns="http://schemas.microsoft.com/win/2004/08/events/event">
          <System><Provider Name="{{provider}}" /><EventID>{{eventId}}</EventID><Level>{{level}}</Level>
            <TimeCreated SystemTime="2026-10-27T22:03:00.0000000Z" /><Channel>System</Channel></System>
          <EventData>{{data}}</EventData>
        </Event>
        """;
}
