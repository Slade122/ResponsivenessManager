//go:build windows

package main

import "testing"

func TestUIHistoryDoesNotMixForegroundWindows(t *testing.T) {
	model := &overlayModel{}
	model.record(telemetrySnapshot{UIProcessID: 42, UIWindowHandle: 1, UIIdentityAvailable: true,
		UIResponseMS: 10, UIResponseAvailable: true}, frameMetricsSnapshot{}, networkFlowSnapshot{})
	model.record(telemetrySnapshot{UIProcessID: 42, UIWindowHandle: 2, UIIdentityAvailable: true,
		UIResponseMS: 20, UIResponseAvailable: true}, frameMetricsSnapshot{}, networkFlowSnapshot{})
	if model.history[metricUIResponse].count != 1 {
		t.Fatal("different windows shared a UI-response graph")
	}
}

func TestDisplaySmoothingDoesNotBlendDifferentAppsOrPeers(t *testing.T) {
	model := &overlayModel{}
	model.record(telemetrySnapshot{},
		frameMetricsSnapshot{ProcessID: 42, FPS: 100, FPSAvailable: true, LatencyMS: 10, LatencyAvailable: true, LatencySource: sourcePCLatency},
		networkFlowSnapshot{ProcessID: 42, Peer: "192.0.2.1", PeerRTTMS: 100, PeerRTTAvailable: true, PeerRTTSource: "TCP"})
	model.record(telemetrySnapshot{},
		frameMetricsSnapshot{ProcessID: 84, FPS: 50, FPSAvailable: true, LatencyMS: 20, LatencyAvailable: true, LatencySource: sourceInputPhoton},
		networkFlowSnapshot{ProcessID: 84, Peer: "192.0.2.2", PeerRTTMS: 20, PeerRTTAvailable: true, PeerRTTSource: "TCP"})
	for metric, expected := range map[metricID]float64{metricFPS: 50, metricLatency: 20, metricRTT: 20} {
		if actual, ok := model.displayValue(metric); !ok || actual != expected {
			t.Fatalf("metric %d blended independent sources: %v/%v", metric, actual, ok)
		}
	}
}

func TestIdleDiskDoesNotProduceAZeroLatencyGraph(t *testing.T) {
	model := &overlayModel{}
	model.record(telemetrySnapshot{DiskAvailable: true}, frameMetricsSnapshot{}, networkFlowSnapshot{})
	if _, ok := model.latestValue(metricDiskLatency); ok {
		t.Fatal("no completed I/O was graphed as measured zero latency")
	}
}
