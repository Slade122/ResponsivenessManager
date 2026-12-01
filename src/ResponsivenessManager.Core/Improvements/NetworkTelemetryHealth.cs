using ResponsivenessManager.Core.Collectors;

namespace ResponsivenessManager.Core.Improvements;

public sealed record NetworkTelemetryHealth(string Label, string Summary, string NextStep, bool RequiresElevation = false)
{
    public static NetworkTelemetryHealth Evaluate(OverlayTelemetry? telemetry)
    {
        if (telemetry is null)
        {
            return new("OFF", "Network readings are disconnected or out of date.",
                "Check Responsiveness Manager's native collection status; an overlay is not required.");
        }

        var interfaceStatus = telemetry.NetworkAvailable
            ? "Machine-wide interface rates are available."
            : "Machine-wide interface rates are also unavailable.";
        var native = telemetry.Source is not null;
        var status = telemetry.NetworkFlowStatus;
        if (status?.Contains("access denied", StringComparison.OrdinalIgnoreCase) == true ||
            status?.Contains("access is denied", StringComparison.OrdinalIgnoreCase) == true)
        {
            return new("ADMIN", "Windows blocked per-app network collection. " + interfaceStatus,
                native ? "Run Responsiveness Manager as administrator to allow native kernel network tracing."
                    : "Restart FrameOverlay as administrator to allow per-app network readings.",
                RequiresElevation: !native);
        }

        if (native)
        {
            var loss = telemetry.NetworkFlowTraceLoss;
            if (loss is { NewEventsLost: > 0 } or { NewRealTimeBuffersLost: > 0 })
            {
                // This is a shared-collector warning, never evidence of network-specific loss.
                return new("WARN", "The combined kernel/Present trace reports recent ETW loss; network impact is unknown. " + interfaceStatus,
                    "Combined-session loss cannot be attributed to network traffic or a particular delayed I/O window. Traffic completeness remains unverified. These are missing ETW measurements, not dropped network packets.");
            }
            if (loss is not { NewEventsLost: 0, NewRealTimeBuffersLost: 0 })
            {
                return new("OFF", "Native trace loss status is unknown. " + interfaceStatus,
                    $"Collection status: {status ?? "no status supplied"}. Historical combined-session totals do not establish current network loss.");
            }
        }
        else if (telemetry.NetworkFlowLostEvents > 0)
        {
            return new("LOST", $"Per-app collection reports {telemetry.NetworkFlowLostEvents} missed activity records. " + interfaceStatus,
                "App traffic totals are incomplete because some activity records were missed. These are missing measurements, not dropped network packets.");
        }

        if (telemetry.NetworkFlowAvailable)
        {
            return new("ACTIVE", (native
                    ? "Observed foreground-app network traffic is available; completeness is unverified. "
                    : "Foreground-app network flow is being collected. ") + interfaceStatus,
                native ? "Readings follow the foreground app's busiest observed endpoint. No new combined kernel/Present loss was reported; this does not prove the delayed traffic window is lossless. Peer RTT is separate and may be unavailable."
                    : "Readings follow the foreground app. Bring the app you want to check to the front.");
        }

        if (status?.Contains("waiting for foreground-app network traffic", StringComparison.OrdinalIgnoreCase) == true)
        {
            return new("IDLE", "Waiting for foreground-app network traffic. " + interfaceStatus,
                native ? "Process and endpoint traffic appears on the Network page. Interface counters do not measure peer RTT, jitter or retransmission share."
                    : "Ping, jitter and resent % show up once the foreground app talks to the network.");
        }

        return new("OFF", "Per-app network collection is unavailable. " + interfaceStatus,
            $"Collection status: {status ?? "no status supplied"}. Restore collection to check per-app traffic.");
    }
}
