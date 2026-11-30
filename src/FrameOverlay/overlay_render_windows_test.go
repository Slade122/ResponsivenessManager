package main

import (
	"math"
	"strings"
	"testing"
)

func TestMetricHistoryRingOrderAndMean(t *testing.T) {
	var history metricHistory
	for value := 1; value <= historySamples+3; value++ {
		history.push(float64(value), true)
	}
	ordered := history.ordered()
	if len(ordered) != historySamples || ordered[0] != 4 || ordered[len(ordered)-1] != historySamples+3 {
		t.Fatalf("ordered() = first %v last %v len %d", ordered[0], ordered[len(ordered)-1], len(ordered))
	}
	history.push(0, false)
	mean, ok := history.recentMean(3)
	want := float64(historySamples+3+historySamples+2) / 2
	if !ok || mean != want {
		t.Fatalf("recentMean() = (%v, %t), want (%v, true) skipping unavailable sample", mean, ok, want)
	}
}

func TestMetricHistoryAllUnavailable(t *testing.T) {
	var history metricHistory
	history.push(math.NaN(), true)
	history.push(5, false)
	if _, ok := history.recentMean(displaySamples); ok {
		t.Fatal("recentMean() reported unavailable samples as available")
	}
}

func TestHeatScaleDirectionAndClamp(t *testing.T) {
	if level := scaleFPS.level(200); level != 0 {
		t.Fatalf("high FPS level = %v, want 0", level)
	}
	if level := scaleFPS.level(10); level != 1 {
		t.Fatalf("low FPS level = %v, want 1", level)
	}
	if level := scaleRTT.level(90); level != 0.5 {
		t.Fatalf("mid RTT level = %v, want 0.5", level)
	}
	if level := neutralHeat.level(1000); level != 0 {
		t.Fatalf("neutral level = %v, want 0", level)
	}
}

func TestHeatColorEndpointsAndUnavailable(t *testing.T) {
	if got := heatColor(0); got != rgb(61, 220, 132) {
		t.Fatalf("heatColor(0) = %06x", got)
	}
	if got := heatColor(1); got != rgb(255, 77, 77) {
		t.Fatalf("heatColor(1) = %06x", got)
	}
	if got := scaleRTT.color(10, false, colorNeutral); got != colorStale {
		t.Fatalf("unavailable color = %06x, want stale", got)
	}
	if got := neutralHeat.color(10, true, colorNeutral); got != colorNeutral {
		t.Fatalf("neutral color = %06x, want neutral", got)
	}
}

func TestPanelSpansHaveStableWidth(t *testing.T) {
	var empty, busy overlayModel
	for index := 0; index < displaySamples; index++ {
		busy.record(
			telemetrySnapshot{
				CpuLoadPercent: 100, CpuLoadAvailable: true, CpuClockMHz: 5470, CpuClockAvailable: true,
				GpuLoadPercent: 99, GpuLoadAvailable: true, GpuTemperatureCelsius: 83, GpuTemperatureAvailable: true,
				GpuClockMHz: 2805, GpuClockAvailable: true, VramUsedMB: 23000, VramUsedAvailable: true, VramTotalMB: 24564,
				MemoryUsedGB: 90.5, MemoryTotalGB: 95.7, MemoryAvailable: true,
				NetworkReceiveMbps: 2345.67, NetworkTransmitMbps: 999.99, NetworkAvailable: true,
				DiskReadMBps: 6543.21, DiskWriteMBps: 4321.09, DiskAvailable: true,
				DiskReadLatencyMS: 12.34, DiskReadLatencyOK: true, DiskWriteLatencyMS: 56.78, DiskWriteLatencyOK: true,
				GpuPowerPercent: 101.2, GpuPowerAvailable: true, MaxCoreLoadPercent: 100, MaxCoreLoadAvailable: true,
				CpuPerformanceLimit: 72, CpuPerformanceLimitOK: true, MaxCoreDPCISRPercent: 45.5, MaxCoreDPCISRAvailable: true,
				WakeLatencyMS: 12.34, WakeLatencyAvailable: true, UIResponseMS: 999.9, UIResponseAvailable: true,
				HardFaultsPerSecond: 99999, HardFaultsAvailable: true,
			},
			frameMetricsSnapshot{FPS: 240, FPSAvailable: true, LatencyMS: 18.2, LatencyAvailable: true, LatencySource: "PC latency",
				frameStats: frameStats{OnePercentLowFPS: 199, OnePercentLowAvailable: true, Hitches: 120, HitchesAvailable: true,
					BatchWorstFrameMS: 40, BatchWorstAvailable: true, Bound: boundGPU}},
			networkFlowSnapshot{PeerRTTMS: 145.5, PeerRTTAvailable: true, PeerRTTSource: "TCP",
				PeerJitterMS: 12.3, PeerJitterOK: true, PeerLossPercent: 12.5, PeerLossOK: true},
		)
	}
	emptyPanels, busyPanels := overlayPanels(&empty), overlayPanels(&busy)
	for index := range emptyPanels {
		if index >= len(busyPanels) || emptyPanels[index].title != busyPanels[index].title {
			t.Fatalf("panel %d mismatch", index)
		}
		if emptyPanels[index].title == "LATENCY" || emptyPanels[index].title == "NETWORK" {
			continue // source labels are dynamic by design
		}
		emptyWidth := spanCharacters(emptyPanels[index].spans(&empty))
		busyWidth := spanCharacters(busyPanels[index].spans(&busy))
		if emptyWidth != busyWidth {
			t.Errorf("%s width changes with data: %d vs %d", emptyPanels[index].title, emptyWidth, busyWidth)
		}
	}
}

func TestPanelSpansFormatAndColor(t *testing.T) {
	var model overlayModel
	model.record(
		telemetrySnapshot{VramUsedMB: 6144, VramUsedAvailable: true, VramTotalMB: 24576,
			DiskReadLatencyMS: 60, DiskReadLatencyOK: true, DiskAvailable: true},
		frameMetricsSnapshot{FPS: 30, FPSAvailable: true},
		networkFlowSnapshot{},
	)
	text := func(title string) (string, []textSpan) {
		for _, panel := range overlayPanels(&model) {
			if panel.title == title {
				spans := panel.spans(&model)
				var builder strings.Builder
				for _, span := range spans {
					builder.WriteString(span.text)
				}
				return builder.String(), spans
			}
		}
		t.Fatalf("panel %s missing", title)
		return "", nil
	}
	if gpu, _ := text("GPU"); !strings.Contains(gpu, "6.0/24GB") {
		t.Fatalf("GPU spans = %q, want VRAM in GB", gpu)
	}
	_, frameSpans := text("FRAME")
	if frameSpans[1].color != heatColor(1) {
		t.Fatalf("30 FPS color = %06x, want problem red", frameSpans[1].color)
	}
	disk, _ := text("DISK")
	if !strings.Contains(disk, "60.00") {
		t.Fatalf("DISK spans = %q", disk)
	}
}

func TestBoundBadgeHungUIAndLimitedClock(t *testing.T) {
	var model overlayModel
	model.record(
		telemetrySnapshot{CpuClockMHz: 3000, CpuClockAvailable: true, CpuPerformanceLimit: 80, CpuPerformanceLimitOK: true,
			GpuClockMHz: 2800, GpuClockAvailable: true, UIHung: true, UIIdentityAvailable: true},
		frameMetricsSnapshot{FPS: 60, FPSAvailable: true, frameStats: frameStats{Bound: boundCPU}},
		networkFlowSnapshot{},
	)
	panels := overlayPanels(&model)
	find := func(title string) []textSpan {
		for _, panel := range panels {
			if panel.title == title {
				return panel.spans(&model)
			}
		}
		t.Fatalf("panel %s missing", title)
		return nil
	}
	frame := find("FRAME")
	if last := frame[len(frame)-1]; strings.TrimSpace(last.text) != boundCPU || last.color != accentCPU {
		t.Fatalf("bound badge = %+v", last)
	}
	var latency strings.Builder
	for _, span := range find("LATENCY") {
		latency.WriteString(span.text)
	}
	if !strings.Contains(latency.String(), "HUNG") {
		t.Fatalf("LATENCY spans = %q, want HUNG", latency.String())
	}
	for _, span := range find("CPU") {
		if strings.TrimSpace(span.text) == "3.00" && span.color != heatColor(1) {
			t.Fatalf("throttled CPU clock color = %06x, want problem red", span.color)
		}
	}
	for _, span := range find("GPU") {
		if strings.TrimSpace(span.text) == "2.80" && span.color != heatColor(0) {
			t.Fatalf("GPU clock without power data = %06x, want good", span.color)
		}
	}
	model.record(telemetrySnapshot{}, frameMetricsSnapshot{frameStats: frameStats{Bound: boundGPU}}, networkFlowSnapshot{})
	if text, _, ok := boundValue(&model); ok {
		t.Fatalf("bound shown without frames: %q", text)
	}
}

func TestUIResponseRequiresAvailableIdentity(t *testing.T) {
	var model overlayModel
	model.record(
		telemetrySnapshot{
			UIProcessID: 42, UIWindowHandle: 1, UIIdentityAvailable: true,
			UIResponseMS: 12, UIResponseAvailable: true,
		},
		frameMetricsSnapshot{},
		networkFlowSnapshot{},
	)
	model.record(
		telemetrySnapshot{
			UIHung: true, UIResponseMS: 900, UIResponseAvailable: true,
		},
		frameMetricsSnapshot{},
		networkFlowSnapshot{},
	)
	if text, _, available := uiResponseValue(&model); available || text != "--" {
		t.Fatalf("UI reading without identity = (%q, %t), want unavailable", text, available)
	}

	model.record(
		telemetrySnapshot{
			UIProcessID: 42, UIWindowHandle: 2, UIIdentityAvailable: true,
			UIHung: true,
		},
		frameMetricsSnapshot{},
		networkFlowSnapshot{},
	)
	if text, _, available := uiResponseValue(&model); !available || text != "HUNG" {
		t.Fatalf("identified hung window = (%q, %t), want HUNG", text, available)
	}
}

func TestHeatColorPaletteIsBounded(t *testing.T) {
	colors := make(map[uint32]struct{})
	for step := -100; step <= 1100; step++ {
		colors[heatColor(float64(step)/1000)] = struct{}{}
	}
	if len(colors) > heatLevels+1 {
		t.Fatalf("heatColor produced %d colors; GDI pen/brush cache would be unbounded", len(colors))
	}
}

func TestGraphRange(t *testing.T) {
	samples := []float64{math.NaN(), 10, 200}
	if got := (overlayGraph{fixedMax: 100}).graphRange(samples); got != 100 {
		t.Fatalf("fixed range = %v", got)
	}
	if got := (overlayGraph{floorMax: 50}).graphRange([]float64{1, 2}); math.Abs(got-55) > 1e-9 {
		t.Fatalf("floor range = %v, want 55", got)
	}
	if got := (overlayGraph{floorMax: 50}).graphRange(samples); math.Abs(got-220) > 1e-9 {
		t.Fatalf("auto range = %v, want 220", got)
	}
}

func TestScaledSizeNeverShowsRawBytes(t *testing.T) {
	cases := map[float64]string{0: "0 KB", 50: "<0.1 KB", 125_000: "122 KB", 2_500_000: "2.4 MB", 6_543_210_000: "6.1 GB"}
	for bytes, want := range cases {
		if got := scaledSize(bytes); got != want {
			t.Errorf("scaledSize(%v) = %q, want %q", bytes, got, want)
		}
	}
}
