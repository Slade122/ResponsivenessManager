using ResponsivenessManager.Core.Collectors;
using ResponsivenessManager.Core.Improvements;
using ResponsivenessManager.Core.Recording;

namespace ResponsivenessManager.Tests;

public sealed class WaitChainGuidanceTests
{
    private static readonly ProcessIdentity Subject = new(101, 10001, "unknown-app.exe");
    private static WaitChainSnapshot Snapshot(IReadOnlyList<WaitChainNode> nodes, bool cycle = false, string? error = null, int uiThread = 42) =>
        new(DateTime.Now, Subject, [new(42, cycle, nodes, error)], "Current state only.", uiThread);

    [Theory]
    [InlineData(0)]
    [InlineData(99)]
    public void UnknownUiThreadDoesNotBlameABlockedWorker(int uiThread)
    {
        var guidance = WaitChainGuidance.Describe(Snapshot([new(8, 3, 101, 42), new(3, 6, 0, 0)], cycle: true, uiThread: uiThread));
        Assert.Contains("could not be established", guidance.Summary);
        Assert.DoesNotContain("wait cycle", guidance.Summary);
    }

    [Fact]
    public void RunningOrUnsupportedWaitIsNotAHealthCertificate()
    {
        var guidance = WaitChainGuidance.Describe(Snapshot([new(8, 2, 101, 42)]));
        Assert.Contains("No supported", guidance.Summary);
        Assert.Contains("Short waits and some wait types can be missed", guidance.NextStep);
    }

    [Fact]
    public void RealUiDependencyGetsRelevantGuidanceWithoutAnExecutableRule()
    {
        var guidance = WaitChainGuidance.Describe(Snapshot(
            [new(8, 3, 101, 42), new(3, 6, 0, 0), new(8, 3, 101, 43)]));
        Assert.Contains("waiting on mutex", guidance.Summary);
        Assert.Contains("same app", guidance.Summary);
        Assert.Contains("before changing unrelated settings", guidance.NextStep);
        Assert.Contains("current wait", guidance.NextStep);
    }

    [Fact]
    public void ExternalOwnerIsNotLifetimeVerifiedByItsPid()
    {
        var guidance = WaitChainGuidance.Describe(Snapshot(
            [new(8, 3, 101, 42), new(4, 6, 0, 0), new(8, 3, 999, 43)]));
        Assert.Contains("PID 999", guidance.Summary);
        Assert.Contains("not verified", guidance.Summary);
        Assert.Contains("do not terminate", guidance.NextStep);
    }

    [Fact]
    public void WindowsReportedCycleDoesNotRecommendKillingItsOwner()
    {
        var guidance = WaitChainGuidance.Describe(Snapshot(
            [new(8, 3, 101, 42), new(3, 6, 0, 0), new(8, 3, 101, 43)], cycle: true));
        Assert.Contains("Windows reported", guidance.Summary);
        Assert.Contains("Preserve unsaved work", guidance.NextStep);
        Assert.Contains("Do not force-stop", guidance.NextStep);
    }

    [Fact]
    public void AccessFailureIsNotConvertedIntoADependency()
    {
        var guidance = WaitChainGuidance.Describe(Snapshot([new(8, 3, 101, 42)], error: "Access denied"));
        Assert.Contains("could not be established", guidance.Summary);
    }

    [Fact]
    public void InaccessibleDependencyIsNotPresentedAsResolved()
    {
        var guidance = WaitChainGuidance.Describe(Snapshot([new(8, 3, 101, 42), new(3, 1, 0, 0)]));
        Assert.Contains("dependency was not identified", guidance.Summary);
        Assert.DoesNotContain("waiting on mutex", guidance.Summary);
    }

    [Fact]
    public void WrongRootProcessCannotBeAttributedToTheUiThread()
    {
        var guidance = WaitChainGuidance.Describe(Snapshot([new(8, 3, 999, 42), new(3, 6, 0, 0)]));
        Assert.Contains("No supported", guidance.Summary);
    }
}
