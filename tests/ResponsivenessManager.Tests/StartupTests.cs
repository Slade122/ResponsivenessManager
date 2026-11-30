using ResponsivenessManager.Core.Startup;

namespace ResponsivenessManager.Tests;

public sealed class StartupTests
{
    [Fact]
    public void PackagedStartupDeclarationsDoNotClaimUserEnabledStateAndCannotEscapePackageRoot()
    {
        var entries = StartupExtendedInventory.ParsePackage(System.Xml.Linq.XElement.Parse("""
            <Package xmlns="http://schemas.microsoft.com/appx/manifest/foundation/windows10"
                     xmlns:desktop="http://schemas.microsoft.com/appx/manifest/desktop/windows10">
              <Applications><Application Id="App" Executable="bin\app.exe">
                <Extensions>
                  <desktop:Extension Category="windows.startupTask">
                    <desktop:StartupTask TaskId="Startup" Enabled="true" DisplayName="Example"/>
                  </desktop:Extension>
                  <desktop:Extension Category="windows.startupTask" Executable="..\outside.exe">
                    <desktop:StartupTask TaskId="Outside" Enabled="false"/>
                  </desktop:Extension>
                  <desktop:Extension Category="windows.other">
                    <desktop:StartupTask TaskId="NotStartup"/>
                  </desktop:Extension>
                </Extensions>
              </Application></Applications>
            </Package>
            """), "Family_test", @"C:\Packages\Example", "S-1-5-21-1");
        Assert.Equal(2, entries.Length);
        Assert.Equal(@"C:\Packages\Example\bin\app.exe", entries[0].Executable);
        Assert.Equal("package:Family_test:App:Startup", entries[0].Id);
        Assert.Equal("Example", entries[0].Name);
        Assert.Null(entries[0].Enabled);
        Assert.Null(entries[1].Executable);
        Assert.Contains("actual StartupTask state", entries[0].Details);
    }

    [Fact]
    public void AutomaticServiceCommandMatchingCannotAttributeInteractiveAppLaunch()
    {
        var entry = Entry("service:Example") with { SessionId = 0 };
        var service = Process("service", 1, 0, 1) with { SessionId = 0 };
        var interactive = Process("interactive", 2, 0, 2) with { SessionId = 1 };
        var result = StartupAttribution.Match([service, interactive], [entry]);
        Assert.Equal(entry.Id, result[0].StartupEntryId);
        Assert.Null(result[1].StartupEntryId);
    }

    [Fact]
    public void StartupComparisonUsesEqualWholeBucketsAfterLogonNotUnequalCaptureTotals()
    {
        var old = new StartupCaptureResult
        {
            Id = "old", AnalysisVersion = 8, StartedUtc = DateTime.UnixEpoch, BootKind = "Full boot", UserSid = "sid",
            LogonOffsetSeconds = 12.2, DurationSeconds = 32, Inventory = [Entry("entry")],
            Processes = [Process("p", 1, 0, 14) with { StartupEntryId = "entry", CpuMilliseconds = 9999,
                ReadBytes = 99, WriteBytes = 0, LogonActivity = [new(12.2, 20, 2, 0), new(17.2, 30, 3, 0), new(27.2, 900, 9, 0)] }]
        };
        var current = old with
        {
            Id = "new", StartedUtc = DateTime.UnixEpoch.AddDays(1), LogonOffsetSeconds = 21, DurationSeconds = 700,
            Processes = [Process("p2", 2, 0, 22) with { StartupEntryId = "entry", CpuMilliseconds = 5555,
                ReadBytes = 55, WriteBytes = 0, LogonActivity = [new(21, 10, 1, 0), new(26, 20, 2, 0), new(36, 1000, 10, 0)] }]
        };
        var comparison = StartupCaptureComparer.Compare(current, [old])!;
        Assert.Equal(new StartupComparisonWindow(12.2, 27.2), comparison.PreviousWindow);
        Assert.Equal(new StartupComparisonWindow(21, 36), comparison.CurrentWindow);
        var entry = Assert.Single(comparison.Entries);
        Assert.Equal(50, entry.Previous.CpuMilliseconds);
        Assert.Equal(30, entry.Current.CpuMilliseconds);
        Assert.Equal(5, entry.Previous.ReadBytes);
        Assert.Equal(1, entry.CurrentLaunchFromLogonSeconds);
        Assert.True(entry.ConfigurationMatches);
        Assert.Null(StartupCaptureComparer.Compare(current with { LogonOffsetSeconds = null }, [old]));
        Assert.Null(StartupCaptureComparer.Compare(current, [old with { UserSid = "other" }]));
    }

    [Fact]
    public void StartupComparisonDoesNotTurnMissingOrLostEvidenceIntoZero()
    {
        var old = new StartupCaptureResult
        {
            Id = "old", AnalysisVersion = 8, StartedUtc = DateTime.UnixEpoch, BootKind = "Full boot", UserSid = "sid",
            LogonOffsetSeconds = 0, DurationSeconds = 120, Inventory = [Entry("entry")],
            Processes = [Process("p", 1, 0, 1) with { StartupEntryId = "entry", CpuMilliseconds = null,
                ReadBytes = null, WriteBytes = 0, LogonActivity = [new(5, null, null, 0)] }]
        };
        var current = old with { Id = "new", StartedUtc = DateTime.UnixEpoch.AddDays(1),
            Inventory = [Entry("entry") with { Command = "changed" }] };
        var entry = Assert.Single(StartupCaptureComparer.Compare(current, [old])!.Entries);
        Assert.False(entry.ConfigurationMatches);
        Assert.Null(entry.Current.CpuMilliseconds);
        Assert.Null(entry.Current.ReadBytes);
        Assert.Equal(0, entry.Current.WriteBytes);
        Assert.Null(Assert.Single(StartupCaptureComparer.Compare(current with { Processes = [] }, [old])!.Entries).Current.WriteBytes);
        Assert.Null(Assert.Single(StartupCaptureComparer.Compare(current with { EventsLost = 1 }, [old])!.Entries).Current.WriteBytes);
    }

    [Fact]
    public void BootReportKeepsOverlappingPhasesAndSignInWaitSeparateFromWallTime()
    {
        var boot = StartupBootReader.Parse(Xml("""
            <Data Name="BootStartTime">2026-11-14T11:36:42.8652946Z</Data>
            <Data Name="BootEndTime">2026-11-14T11:40:08.1789630Z</Data>
            <Data Name="BootTime">35025</Data><Data Name="MainPathBootTime">16325</Data>
            <Data Name="BootPostBootTime">18700</Data><Data Name="UserLogonWaitDuration">99786</Data>
            <Data Name="BootExplorerInitTime">1751</Data><Data Name="BootNumStartupApps">12</Data>
            """))!;

        Assert.Equal(35025, boot.BootMilliseconds);
        Assert.Equal(16325, boot.MainPathMilliseconds);
        Assert.Equal(18700, boot.PostBootMilliseconds);
        Assert.Equal(99786, boot.SignInWaitMilliseconds);
        Assert.True((boot.BootEndUtc - boot.BootStartUtc)?.TotalMilliseconds > boot.BootMilliseconds);
        Assert.Equal(1751, Assert.Single(boot.Phases).Milliseconds);
        Assert.NotEqual(boot.ReportedUtc, boot.BootStartUtc);
        Assert.Equal(DateTimeKind.Utc, boot.BootStartUtc!.Value.Kind);
    }

    [Fact]
    public void MissingAndInvalidBootDurationsNeverBecomeZeroOrWallTime()
    {
        var boot = StartupBootReader.Parse(Xml("""
            <Data Name="BootStartTime">2026-11-14T11:36:42Z</Data>
            <Data Name="BootEndTime">2026-11-14T11:40:08Z</Data>
            <Data Name="BootTime">NaN</Data><Data Name="MainPathBootTime">-12</Data>
            """))!;

        Assert.Null(boot.BootMilliseconds);
        Assert.Null(boot.MainPathMilliseconds);
        Assert.Null(boot.PostBootMilliseconds);
        Assert.Null(boot.SignInWaitMilliseconds);
        Assert.Equal(2, boot.Warnings.Length);
    }

    [Fact]
    public void BootReportBuildsTimelineOnlyFromReportedOffsets()
    {
        var boot = StartupBootReader.Parse(Xml("""
            <Data Name="BootTime">40000</Data><Data Name="MainPathBootTime">20000</Data>
            <Data Name="BootPostBootTime">20000</Data>
            <Data Name="BootPNPInitStartTimeMS">100</Data><Data Name="BootPNPInitDuration">2000</Data>
            <Data Name="SystemPNPInitStartTimeMS">2200</Data><Data Name="SystemPNPInitDuration">100</Data>
            <Data Name="SessionInitStartTimeMS">2400</Data><Data Name="WinLogonStartTimeMS">15000</Data>
            """))!;

        Assert.Collection(boot.Timeline,
            segment => Assert.Equal(("Boot PnP", 100, 2000), (segment.Name, segment.StartMilliseconds, segment.DurationMilliseconds)),
            segment => Assert.Equal(("System PnP", 2200, 100), (segment.Name, segment.StartMilliseconds, segment.DurationMilliseconds)),
            segment => Assert.Equal(("Session initialization", 2400, 12600), (segment.Name, segment.StartMilliseconds, segment.DurationMilliseconds)),
            segment => Assert.Equal(("Winlogon to main-path complete", 15000, 5000), (segment.Name, segment.StartMilliseconds, segment.DurationMilliseconds)),
            segment => Assert.Equal(("Post-boot", 20000, 20000), (segment.Name, segment.StartMilliseconds, segment.DurationMilliseconds)));
    }

    [Fact]
    public void BootReportRejectsTimelineIntervalsBeyondReportedBootDuration()
    {
        var boot = StartupBootReader.Parse(Xml("""
            <Data Name="BootTime">1000</Data><Data Name="MainPathBootTime">800</Data>
            <Data Name="BootPostBootTime">200</Data>
            <Data Name="BootPNPInitStartTimeMS">900</Data><Data Name="BootPNPInitDuration">200</Data>
            """))!;

        Assert.Equal("Post-boot", Assert.Single(boot.Timeline).Name);
        Assert.Contains(boot.Warnings, warning => warning.Contains("Boot PnP", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(101, "Application")]
    [InlineData(102, "Driver")]
    [InlineData(103, "Service")]
    [InlineData(110, "Session manager")]
    public void StartupDiagnosticsXmlProvidesDegradedItemDurationsWithoutWpr(int eventId, string category)
    {
        var parsed = StartupBootReader.ParseDiagnostic(DiagnosticXml(eventId, """
            <Data Name="StartTime">2026-11-18T10:58:57.8529530Z</Data>
            <Data Name="Name">sample.exe</Data><Data Name="FriendlyName">Sample</Data>
            <Data Name="Path">C:\Apps\sample.exe</Data><Data Name="Version">1.2</Data>
            <Data Name="TotalTime">2500</Data><Data Name="DegradationTime">500</Data>
            """));

        Assert.NotNull(parsed);
        Assert.Equal(category, parsed.Category);
        Assert.Equal(2500, parsed.TotalMilliseconds);
        Assert.Equal(500, parsed.DegradationMilliseconds);
        Assert.Equal(DateTimeOffset.Parse("2026-11-18T10:58:57.8529530Z").UtcDateTime, parsed.StartUtc);
    }

    [Fact]
    public void BaselineNeverMixesFastStartupWithFullBootOrUnknownTransitions()
    {
        var full = Boot("full", "Full boot", 20, 2000);
        var previous = Boot("previous", "Full boot", 19, 1000);
        var fast = Boot("fast", "Fast Startup", 18, 30);
        var baseline = StartupHistory.Baseline(full, [full, previous, fast]);

        Assert.Equal(1, baseline.Count);
        Assert.Equal(1000, baseline.MainPathMilliseconds);
        Assert.Null(StartupHistory.Baseline(full with { BootKind = "Unknown" }, [previous]).MainPathMilliseconds);
    }

    [Fact]
    public void MatchedProcessCostsAreNotBootElapsedAndDoNotFillMissingValues()
    {
        var capture = new StartupCaptureResult
        {
            Id = "capture", Processes =
            [
                Process("a", 1, 0, 0) with { StartupEntryId = "entry", CpuMilliseconds = 5000, ReadBytes = 10, WriteBytes = 20 },
                Process("b", 2, 1, 1) with { StartupEntryId = "entry", CpuMilliseconds = 2000, ReadBytes = null, WriteBytes = 30 },
                Process("other", 3, 0, 1) with { CpuMilliseconds = 99999, ReadBytes = 99999, WriteBytes = 99999 },
            ],
        };
        var costs = StartupHistory.ProcessCosts(capture);
        Assert.Equal(7000, costs.CpuMilliseconds);
        Assert.Null(costs.ReadBytes);
        Assert.Equal(50, costs.WriteBytes);
        Assert.Null(StartupHistory.ProcessCosts(null).CpuMilliseconds);
    }

    [Fact]
    public void ConfigurationComparisonRequiresMatchingCompleteRecordingContexts()
    {
        var previous = new StartupCaptureResult
        {
            Id = "old", StartedUtc = new DateTime(2026, 11, 10), BootKind = "Full boot",
            UserSid = "S-1-5-21-1", CpuMethod = "Sampled", Inventory = [Entry("changed"), Entry("removed")],
        };
        var current = previous with
        {
            Id = "new", StartedUtc = new DateTime(2026, 11, 11),
            Inventory = [Entry("changed") with { Command = "different" }, Entry("added")],
        };
        Assert.Equal((1, 1, 1), StartupHistory.ConfigurationChanges(current, [previous]));
        Assert.Null(StartupHistory.ConfigurationChanges(current with { Partial = true }, [previous]));
        Assert.Null(StartupHistory.ConfigurationChanges(current, [previous with { BootKind = "Fast Startup" }]));
    }

    [Fact]
    public void CommandMatchingRequiresFullPathArgumentsAndUserIdentity()
    {
        var entry = Entry("entry") with { Arguments = "--Mode \"two words\"", UserSid = "S-1-5-21-1" };
        var exact = Process("exact", 10, 0, 1) with
        {
            CommandLine = "\"C:\\Apps\\app.exe\" --Mode \"two words\"", UserSid = entry.UserSid,
        };
        var wrongUser = exact with { Id = "other-user", ProcessId = 11, UserSid = "S-1-5-21-2" };
        var wrongCase = exact with { Id = "other-arguments", ProcessId = 12, CommandLine = "\"C:\\Apps\\app.exe\" --mode \"two words\"" };
        var basename = exact with { Id = "basename", ProcessId = 13, Image = "app.exe" };
        var matches = StartupAttribution.Match([exact, wrongUser, wrongCase, basename], [entry]);

        Assert.Equal("entry", matches[0].StartupEntryId);
        Assert.All(matches.Skip(1), match => Assert.Null(match.StartupEntryId));
    }

    [Fact]
    public void AmbiguousCommandsAndDisabledEntriesAreNotGuessed()
    {
        var process = Process("process", 10, 0, 1);
        Assert.Null(Assert.Single(StartupAttribution.Match([process], [Entry("a"), Entry("b")])).StartupEntryId);
        Assert.Null(Assert.Single(StartupAttribution.Match([process], [Entry("a") with { Enabled = false }])).StartupEntryId);
        Assert.Equal("a", Assert.Single(StartupAttribution.Match([process], [Entry("a") with { Enabled = null }])).StartupEntryId);
    }

    [Fact]
    public void ChildrenUseTheParentLifetimeAtTheirLaunchNotItsReusedPid()
    {
        var launcher = Process("launcher", 10, 0, 1) with { ExitSeconds = 3 };
        var child = Process("child", 20, 10, 2) with { Image = @"C:\Apps\child.exe" };
        var reused = Process("reused", 10, 0, 4) with { Image = @"C:\Other\other.exe" };
        var unrelatedChild = Process("unrelated-child", 30, 10, 5) with { Image = @"C:\Other\child.exe" };
        var result = StartupAttribution.Match([launcher, child, reused, unrelatedChild], [Entry("startup")]);

        Assert.Equal("startup", result[1].StartupEntryId);
        Assert.Null(result[2].StartupEntryId);
        Assert.Null(result[3].StartupEntryId);
        Assert.Contains("Child", result[1].Attribution);
    }

    [Theory]
    [InlineData(0x1000)]
    [InlineData(0x400)]
    [InlineData(0x40000)]
    [InlineData(0x400000)]
    public void OfflineRecallAndReparseStartupFilesAreNotOpened(int flags) =>
        Assert.False(StartupInventoryReader.CanReadFile((FileAttributes)flags));

    private static StartupEntry Entry(string id) => new()
    {
        Id = id, Name = "App", Source = "User Run", Command = "\"C:\\Apps\\app.exe\"",
        Executable = @"C:\Apps\app.exe", Arguments = "",
    };

    private static StartupProcessObservation Process(string id, int pid, int parent, double start) => new()
    {
        Id = id, ProcessId = pid, ParentProcessId = parent, SessionId = 1, Image = @"C:\Apps\app.exe",
        CommandLine = "\"C:\\Apps\\app.exe\"", LaunchSeconds = start,
    };

    private static StartupBootRecord Boot(string id, string kind, int day, double main) => new()
    {
        Id = id, ReportedUtc = new DateTime(2026, 11, day, 0, 0, 0, DateTimeKind.Utc),
        BootKind = kind, MainPathMilliseconds = main,
    };

    private static string Xml(string data) => $$"""
        <Event xmlns="http://schemas.microsoft.com/win/2004/08/events/event">
        <System><Provider Name="Microsoft-Windows-Diagnostics-Performance"/><EventID>100</EventID>
        <TimeCreated SystemTime="2026-11-14T11:40:11Z"/><EventRecordID>123</EventRecordID></System>
        <EventData>{{data}}</EventData></Event>
        """;

    private static string DiagnosticXml(int eventId, string data) => $$"""
        <Event xmlns="http://schemas.microsoft.com/win/2004/08/events/event">
        <System><Provider Name="Microsoft-Windows-Diagnostics-Performance"/><EventID>{{eventId}}</EventID>
        <TimeCreated SystemTime="2026-11-18T10:58:57Z"/><EventRecordID>456</EventRecordID></System>
        <EventData>{{data}}</EventData></Event>
        """;
}
