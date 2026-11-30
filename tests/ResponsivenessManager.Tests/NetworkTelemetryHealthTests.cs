using ResponsivenessManager.Core.Collectors;
using ResponsivenessManager.Core.Improvements;

namespace ResponsivenessManager.Tests;

public sealed class NetworkTelemetryHealthTests
{
    [Theory]
    [InlineData("EnableTraceEx2 failed: Access is denied.")]
    [InlineData("ETW: ACCESS DENIED")]
    public void PermissionsOfferElevationWithoutBlamingNetwork(string status)
    {
        var result = NetworkTelemetryHealth.Evaluate(new()
        {
            NetworkFlowStatus = status,
            NetworkAvailable = true,
        });

        Assert.Equal("ADMIN", result.Label);
        Assert.True(result.RequiresElevation);
        Assert.Contains("interface rates are available", result.Summary);
        Assert.Contains("Restart FrameOverlay as administrator", result.NextStep);
    }

    [Fact]
    public void LostEventsOverrideAvailableFlowAndAreNotPacketLoss()
    {
        var result = NetworkTelemetryHealth.Evaluate(new()
        {
            NetworkFlowAvailable = true,
            NetworkFlowLostEvents = 12,
        });

        Assert.Equal("LOST", result.Label);
        Assert.False(result.RequiresElevation);
        Assert.Contains("12", result.Summary);
        Assert.Contains("not dropped network packets", result.NextStep);
    }

    [Fact]
    public void PermissionFailureTakesPrecedenceOverLostEvents()
    {
        var result = NetworkTelemetryHealth.Evaluate(new()
        {
            NetworkFlowLostEvents = 12,
            NetworkFlowStatus = "Access is denied.",
        });

        Assert.Equal("ADMIN", result.Label);
        Assert.True(result.RequiresElevation);
    }

    [Fact]
    public void IdleFlowDoesNotRecommendRestart()
    {
        var result = NetworkTelemetryHealth.Evaluate(new()
        {
            NetworkFlowStatus = "Waiting for foreground-app network traffic",
        });

        Assert.Equal("IDLE", result.Label);
        Assert.False(result.RequiresElevation);
        Assert.Contains("once the foreground app talks to the network", result.NextStep);
    }

    [Fact]
    public void ActiveFlowDoesNotClaimSelectedProcessAttribution()
    {
        var result = NetworkTelemetryHealth.Evaluate(new() { NetworkFlowAvailable = true });

        Assert.Equal("ACTIVE", result.Label);
        Assert.False(result.RequiresElevation);
        Assert.Contains("Readings follow the foreground app", result.NextStep);
        Assert.Contains("interface rates are also unavailable", result.Summary);
    }

    [Fact]
    public void StaleOrDisconnectedTelemetryDoesNotOfferElevation()
    {
        var result = NetworkTelemetryHealth.Evaluate(null);

        Assert.Equal("OFF", result.Label);
        Assert.False(result.RequiresElevation);
        Assert.Contains("disconnected or out of date", result.Summary);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("Provider unavailable")]
    public void UnknownFailurePreservesCollectorStatus(string? status)
    {
        var result = NetworkTelemetryHealth.Evaluate(new() { NetworkFlowStatus = status });

        Assert.Equal("OFF", result.Label);
        Assert.False(result.RequiresElevation);
        Assert.Contains(status ?? "no status supplied", result.NextStep);
    }
}
