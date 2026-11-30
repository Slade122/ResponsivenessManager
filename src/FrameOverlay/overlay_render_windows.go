package main

import (
	"fmt"
	"math"
	"syscall"
	"unsafe"
)

const (
	historySeconds  = 10
	historySamples  = historySeconds * 1000 / refreshMillis
	displaySamples  = 1000 / refreshMillis
	panelHeight     = 40
	panelGap        = 6
	panelPadding    = 8
	panelTop        = 1
	accentWidth     = 3
	titleTop        = 3
	valuesTop       = 19
	elementGap      = 10
	graphTop        = 5
	graphHeight     = 12
	minimumGraphPx  = 70
	heatLevels      = 24
	transparencyKey = 0x00FF00FF
)

var (
	createCompatibleDC     = gdi32.NewProc("CreateCompatibleDC")
	createCompatibleBitmap = gdi32.NewProc("CreateCompatibleBitmap")
	bitBlt                 = gdi32.NewProc("BitBlt")
	deleteDC               = gdi32.NewProc("DeleteDC")
	createPen              = gdi32.NewProc("CreatePen")
	moveToEx               = gdi32.NewProc("MoveToEx")
	lineTo                 = gdi32.NewProc("LineTo")
	getTextExtentPoint32   = gdi32.NewProc("GetTextExtentPoint32W")
)

var (
	colorPanel      = rgb(20, 25, 32)
	colorGraph      = rgb(12, 16, 21)
	colorGridLine   = rgb(36, 43, 52)
	colorLabel      = rgb(125, 138, 152)
	colorNeutral    = rgb(232, 237, 242)
	colorStale      = rgb(84, 94, 106)
	accentFrame     = rgb(83, 214, 197)
	accentLatency   = rgb(167, 139, 250)
	accentGPU       = rgb(79, 195, 247)
	accentCPU       = rgb(244, 143, 177)
	accentMemory    = rgb(206, 147, 216)
	accentNetwork   = rgb(128, 203, 196)
	accentDisk      = rgb(176, 190, 197)
	accentSystem    = rgb(255, 202, 120)
	heatColorStops  = [...]heatStop{{0, 61, 220, 132}, {0.35, 190, 225, 70}, {0.55, 245, 213, 71}, {0.78, 255, 149, 64}, {1, 255, 77, 77}}
	neutralHeat     = heatScale{}
	scaleFPS        = heatScale{good: 120, bad: 30, enabled: true}
	scaleFrameTime  = heatScale{good: 8.33, bad: 33.3, enabled: true}
	scaleLatency    = heatScale{good: 20, bad: 80, enabled: true}
	scaleLoad       = heatScale{good: 60, bad: 98, enabled: true}
	scaleGPUTemp    = heatScale{good: 65, bad: 90, enabled: true}
	scaleCPUTemp    = heatScale{good: 70, bad: 95, enabled: true}
	scaleMemory     = heatScale{good: 70, bad: 95, enabled: true}
	scaleRTT        = heatScale{good: 30, bad: 150, enabled: true}
	scaleDiskLatncy = heatScale{good: 5, bad: 50, enabled: true}
	scaleHitches    = heatScale{good: 0, bad: 10, enabled: true}
	scaleCoreLoad   = heatScale{good: 75, bad: 99, enabled: true}
	scaleCPULimit   = heatScale{good: 100, bad: 80, enabled: true}
	scaleLimitUse   = heatScale{good: 80, bad: 98, enabled: true}
	scaleGPUPower   = heatScale{good: 85, bad: 100, enabled: true}
	scaleDPC        = heatScale{good: 5, bad: 30, enabled: true}
	scaleWake       = heatScale{good: 1, bad: 5, enabled: true}
	scaleUI         = heatScale{good: 20, bad: 200, enabled: true}
	scaleHardFaults = heatScale{good: 100, bad: 2000, enabled: true}
	scaleJitter     = heatScale{good: 2, bad: 20, enabled: true}
	scaleLoss       = heatScale{good: 0, bad: 2, enabled: true}
)

type metricID int

const (
	metricFPS metricID = iota
	metricWorstFrame
	metricOnePercentLow
	metricHitches
	metricLatency
	metricUIResponse
	metricGPUPower
	metricCPUMaxCore
	metricCPULimit
	metricDPC
	metricWake
	metricHardFaults
	metricJitter
	metricLoss
	metricGPULoad
	metricGPUTemperature
	metricGPUClock
	metricVRAMUsed
	metricCPULoad
	metricCPUClock
	metricCPUTemperature
	metricCPUPower
	metricCPULimitUse
	metricMemoryUsed
	metricNetworkReceive
	metricNetworkTransmit
	metricRTT
	metricDiskRead
	metricDiskWrite
	metricDiskReadLatency
	metricDiskWriteLatency
	metricDiskLatency
	metricCount
)

// metricHistory is a fixed ring of samples; NaN marks an unavailable sample.
type metricHistory struct {
	values [historySamples]float64
	next   int
	count  int
}

func (h *metricHistory) push(value float64, available bool) {
	if !available || math.IsNaN(value) || math.IsInf(value, 0) {
		value = math.NaN()
	}
	h.values[h.next] = value
	h.next = (h.next + 1) % len(h.values)
	if h.count < len(h.values) {
		h.count++
	}
}

// ordered returns samples oldest to newest.
func (h *metricHistory) ordered() []float64 {
	result := make([]float64, h.count)
	start := (h.next - h.count + len(h.values)) % len(h.values)
	for index := range result {
		result[index] = h.values[(start+index)%len(h.values)]
	}
	return result
}

// recentMean averages the available samples among the newest count samples.
func (h *metricHistory) recentMean(count int) (float64, bool) {
	var total float64
	var available int
	for offset := 1; offset <= count && offset <= h.count; offset++ {
		value := h.values[(h.next-offset+len(h.values))%len(h.values)]
		if !math.IsNaN(value) {
			total += value
			available++
		}
	}
	if available == 0 {
		return 0, false
	}
	return total / float64(available), true
}

type overlayModel struct {
	history       [metricCount]metricHistory
	latencySource string
	rttSource     string
	bound         string
	uiHung        bool
	cpuLimitsOpen bool
	memoryTotalGB float64
	vramTotalMB   float64
	framePID      uint32
	frameSwap     uint64
	pacingSource  string
	networkFlow   networkFlowKey
	uiPID         uint32
	uiWindow      uint64
	uiIdentityOK  bool
	managerStatus string
}

func (m *overlayModel) reset() {
	*m = overlayModel{}
}

func (m *overlayModel) record(sensors telemetrySnapshot, frame frameMetricsSnapshot, network networkFlowSnapshot) {
	if sensors.UIProcessID != m.uiPID || sensors.UIWindowHandle != m.uiWindow || sensors.UIIdentityAvailable != m.uiIdentityOK {
		m.history[metricUIResponse] = metricHistory{}
		m.uiPID, m.uiWindow, m.uiIdentityOK = sensors.UIProcessID, sensors.UIWindowHandle, sensors.UIIdentityAvailable
	}
	if frame.ProcessID != m.framePID || frame.SwapChain != m.frameSwap || frame.PacingSource != m.pacingSource {
		for _, metric := range []metricID{metricFPS, metricWorstFrame, metricOnePercentLow, metricHitches, metricLatency} {
			m.history[metric] = metricHistory{}
		}
		m.framePID, m.frameSwap, m.pacingSource = frame.ProcessID, frame.SwapChain, frame.PacingSource
	}
	if frame.LatencySource != m.latencySource {
		m.history[metricLatency] = metricHistory{}
	}
	flowKey := networkFlowKey{pid: network.ProcessID, protocol: network.Protocol, localIP: network.Local,
		localPort: network.LocalPort, peerIP: network.Peer, peerPort: network.Port}
	if flowKey != m.networkFlow || network.PeerRTTSource != m.rttSource {
		for _, metric := range []metricID{metricRTT, metricJitter, metricLoss} {
			m.history[metric] = metricHistory{}
		}
		m.networkFlow = flowKey
	}
	m.history[metricFPS].push(frame.FPS, frame.FPSAvailable)
	m.history[metricWorstFrame].push(frame.BatchWorstFrameMS, frame.BatchWorstAvailable)
	m.history[metricOnePercentLow].push(frame.OnePercentLowFPS, frame.OnePercentLowAvailable)
	m.history[metricHitches].push(float64(frame.Hitches), frame.HitchesAvailable)
	m.history[metricLatency].push(frame.LatencyMS, frame.LatencyAvailable)
	m.history[metricUIResponse].push(sensors.UIResponseMS, sensors.UIResponseAvailable && sensors.UIIdentityAvailable)
	m.history[metricGPUPower].push(sensors.GpuPowerPercent, sensors.GpuPowerAvailable)
	m.history[metricCPUMaxCore].push(sensors.MaxCoreLoadPercent, sensors.MaxCoreLoadAvailable)
	m.history[metricCPULimit].push(sensors.CpuPerformanceLimit, sensors.CpuPerformanceLimitOK)
	m.history[metricDPC].push(sensors.MaxCoreDPCISRPercent, sensors.MaxCoreDPCISRAvailable)
	m.history[metricWake].push(sensors.WakeLatencyMS, sensors.WakeLatencyAvailable)
	m.history[metricHardFaults].push(sensors.HardFaultsPerSecond, sensors.HardFaultsAvailable)
	m.history[metricJitter].push(network.PeerJitterMS, network.PeerJitterOK)
	m.history[metricLoss].push(network.PeerLossPercent, network.PeerLossOK)
	m.bound = ""
	if frame.FPSAvailable {
		m.bound = frame.Bound
	}
	m.uiHung = sensors.UIHung && sensors.UIIdentityAvailable
	m.history[metricGPULoad].push(sensors.GpuLoadPercent, sensors.GpuLoadAvailable)
	m.history[metricGPUTemperature].push(sensors.GpuTemperatureCelsius, sensors.GpuTemperatureAvailable)
	m.history[metricGPUClock].push(sensors.GpuClockMHz, sensors.GpuClockAvailable)
	m.history[metricVRAMUsed].push(sensors.VramUsedMB, sensors.VramUsedAvailable)
	m.history[metricCPULoad].push(sensors.CpuLoadPercent, sensors.CpuLoadAvailable)
	m.history[metricCPUClock].push(sensors.CpuClockMHz, sensors.CpuClockAvailable)
	m.history[metricCPUTemperature].push(sensors.CpuTemperatureCelsius, sensors.CpuTemperatureAvailable)
	m.history[metricCPUPower].push(sensors.CpuPackagePowerWatts, sensors.CpuPackagePowerOK)
	limitUse, limitsOpen, limitUseOK := cpuPowerLimitUse(sensors)
	m.history[metricCPULimitUse].push(limitUse, limitUseOK)
	m.cpuLimitsOpen = limitsOpen
	m.history[metricMemoryUsed].push(sensors.MemoryUsedGB, sensors.MemoryAvailable)
	m.history[metricNetworkReceive].push(sensors.NetworkReceiveMbps, sensors.NetworkAvailable)
	m.history[metricNetworkTransmit].push(sensors.NetworkTransmitMbps, sensors.NetworkAvailable)
	m.history[metricRTT].push(network.PeerRTTMS, network.PeerRTTAvailable)
	m.history[metricDiskRead].push(sensors.DiskReadMBps, sensors.DiskAvailable)
	m.history[metricDiskWrite].push(sensors.DiskWriteMBps, sensors.DiskAvailable)
	m.history[metricDiskReadLatency].push(sensors.DiskReadLatencyMS, sensors.DiskReadLatencyOK)
	m.history[metricDiskWriteLatency].push(sensors.DiskWriteLatencyMS, sensors.DiskWriteLatencyOK)
	worstDiskLatency, worstDiskLatencyOK := worstOf(
		sensors.DiskReadLatencyMS, sensors.DiskReadLatencyOK,
		sensors.DiskWriteLatencyMS, sensors.DiskWriteLatencyOK)
	m.history[metricDiskLatency].push(worstDiskLatency, worstDiskLatencyOK)
	m.latencySource = frame.LatencySource
	m.rttSource = network.PeerRTTSource
	if sensors.MemoryTotalGB > 0 {
		m.memoryTotalGB = sensors.MemoryTotalGB
	}
	if sensors.VramTotalMB > 0 {
		m.vramTotalMB = sensors.VramTotalMB
	}
}

// worstOf returns the larger available value; idle is not a completed I/O measurement.
func worstOf(first float64, firstOK bool, second float64, secondOK bool) (float64, bool) {
	switch {
	case firstOK && secondOK:
		return math.Max(first, second), true
	case firstOK:
		return first, true
	case secondOK:
		return second, true
	default:
		return 0, false
	}
}

// displayValue is the one-second mean used for text so digits stay readable
// while graphs keep full sample resolution.
func (m *overlayModel) displayValue(metric metricID) (float64, bool) {
	return m.history[metric].recentMean(displaySamples)
}

// latestValue is used for values that are already windowed at the source
// (rolling maxima, 1% lows, hitch counts); averaging them again hides spikes.
func (m *overlayModel) latestValue(metric metricID) (float64, bool) {
	return m.history[metric].recentMean(1)
}

type heatScale struct {
	good    float64
	bad     float64
	enabled bool
}

// level maps a value onto 0 (good) .. 1 (problem), in either direction.
func (s heatScale) level(value float64) float64 {
	if !s.enabled || s.good == s.bad {
		return 0
	}
	return math.Max(0, math.Min(1, (value-s.good)/(s.bad-s.good)))
}

type heatStop struct {
	position         float64
	red, green, blue float64
}

func rgb(red, green, blue uint8) uint32 {
	return uint32(red) | uint32(green)<<8 | uint32(blue)<<16
}

func heatColor(level float64) uint32 {
	level = math.Round(math.Max(0, math.Min(1, level))*heatLevels) / heatLevels
	for index := 1; index < len(heatColorStops); index++ {
		upper := heatColorStops[index]
		if level > upper.position {
			continue
		}
		lower := heatColorStops[index-1]
		fraction := (level - lower.position) / (upper.position - lower.position)
		mix := func(from, to float64) uint8 { return uint8(math.Round(from + (to-from)*fraction)) }
		return rgb(mix(lower.red, upper.red), mix(lower.green, upper.green), mix(lower.blue, upper.blue))
	}
	last := heatColorStops[len(heatColorStops)-1]
	return rgb(uint8(last.red), uint8(last.green), uint8(last.blue))
}

func (s heatScale) color(value float64, available bool, neutral uint32) uint32 {
	if !available {
		return colorStale
	}
	if !s.enabled {
		return neutral
	}
	return heatColor(s.level(value))
}

type textSpan struct {
	text  string
	color uint32
}

type overlayItem struct {
	label string
	unit  string
	width int
	value func(*overlayModel) (text string, heatInput float64, available bool)
	scale heatScale
	// color overrides heat coloring for categorical values.
	color func(*overlayModel) uint32
}

type overlayGraph struct {
	metric   metricID
	scale    heatScale
	floorMax float64
	fixedMax float64
}

type overlayPanel struct {
	title  string
	accent uint32
	items  []overlayItem
	graph  *overlayGraph
}

func metricValue(metric metricID, format string) func(*overlayModel) (string, float64, bool) {
	return func(model *overlayModel) (string, float64, bool) {
		value, ok := model.displayValue(metric)
		if !ok {
			return "--", 0, false
		}
		return fmt.Sprintf(format, value), value, true
	}
}

const (
	bytesPerMegabit         = 125_000
	bytesPerDecimalMegabyte = 1_000_000
)

// byteRateValue shows a per-second rate scaled through KB/MB/GB (1024-based); raw bytes and bits are never shown.
func byteRateValue(metric metricID, bytesPerUnit float64) func(*overlayModel) (string, float64, bool) {
	return func(model *overlayModel) (string, float64, bool) {
		value, ok := model.displayValue(metric)
		if !ok {
			return "--", 0, false
		}
		return scaledSize(value * bytesPerUnit), value, true
	}
}

func scaledSize(bytes float64) string {
	units := [...]string{"KB", "MB", "GB", "TB"}
	value := math.Abs(bytes) / 1024
	if value == 0 {
		return "0 KB"
	}
	unit := 0
	for value >= 1000 && unit < len(units)-1 {
		value /= 1024
		unit++
	}
	switch {
	case value < 0.1:
		return "<0.1 " + units[unit]
	case value < 100:
		return fmt.Sprintf("%.1f %s", value, units[unit])
	default:
		return fmt.Sprintf("%.0f %s", value, units[unit])
	}
}

func clockValue(metric metricID) func(*overlayModel) (string, float64, bool) {
	return func(model *overlayModel) (string, float64, bool) {
		value, ok := model.displayValue(metric)
		if !ok {
			return "--", 0, false
		}
		if value >= 1000 {
			return fmt.Sprintf("%.2f", value/1000), value, true
		}
		return fmt.Sprintf("%.0fM", value), value, true
	}
}

func usageValue(metric metricID, total func(*overlayModel) float64, divisor float64, format string) func(*overlayModel) (string, float64, bool) {
	return func(model *overlayModel) (string, float64, bool) {
		used, ok := model.displayValue(metric)
		capacity := total(model)
		if !ok || capacity <= 0 {
			return "--", 0, false
		}
		return fmt.Sprintf(format, used/divisor, capacity/divisor), used / capacity * 100, true
	}
}

func latestMetricValue(metric metricID, format string) func(*overlayModel) (string, float64, bool) {
	return func(model *overlayModel) (string, float64, bool) {
		value, ok := model.latestValue(metric)
		if !ok {
			return "--", 0, false
		}
		return fmt.Sprintf(format, value), value, true
	}
}

// limitedClockValue shows the clock but heats it by what is limiting it
// (CPU performance limit or GPU power draw against its cap).
func limitedClockValue(clock, limiter metricID, scale heatScale) func(*overlayModel) (string, float64, bool) {
	return func(model *overlayModel) (string, float64, bool) {
		text, value, ok := clockValue(clock)(model)
		if !ok {
			return text, value, ok
		}
		if limit, limitOK := model.displayValue(limiter); limitOK {
			return text, limit, true
		}
		return text, scale.good, true
	}
}

func boundValue(model *overlayModel) (string, float64, bool) {
	if model.bound == "" {
		return "--", 0, false
	}
	return model.bound, 0, true
}

func boundColor(model *overlayModel) uint32 {
	switch model.bound {
	case boundGPU:
		return accentGPU
	case boundCPU:
		return accentCPU
	default:
		return heatColor(0)
	}
}

func uiResponseValue(model *overlayModel) (string, float64, bool) {
	if model.uiHung {
		return "HUNG", scaleUI.bad, true
	}
	return latestMetricValue(metricUIResponse, "%.1f")(model)
}

func latencyLabel(source string) string {
	switch source {
	case sourcePCLatency:
		return "PC"
	case sourceInputPhoton:
		return "IN→PH"
	default:
		return "LAT"
	}
}

func overlayPanels(model *overlayModel) []overlayPanel {
	rttLabel := "RTT"
	if model.rttSource != "" {
		rttLabel = model.rttSource
	}
	frameTitle := "FRAME"
	if model.managerStatus != "" {
		frameTitle += " · " + model.managerStatus
	}
	return []overlayPanel{
		{
			title: frameTitle, accent: accentFrame,
			items: []overlayItem{
				{label: "FPS", width: 4, value: metricValue(metricFPS, "%.0f"), scale: scaleFPS},
				{label: "1%L", width: 4, value: latestMetricValue(metricOnePercentLow, "%.0f"), scale: scaleFPS},
				{label: "HITCH", width: 3, value: latestMetricValue(metricHitches, "%.0f"), scale: scaleHitches},
				{label: "", width: 3, value: boundValue, color: boundColor},
			},
			graph: &overlayGraph{metric: metricWorstFrame, scale: scaleFrameTime, floorMax: 20},
		},
		{
			title: "LATENCY", accent: accentLatency,
			items: []overlayItem{
				{label: latencyLabel(model.latencySource), width: 6, unit: "ms", value: metricValue(metricLatency, "%.2f"), scale: scaleLatency},
				{label: "UI", width: 5, unit: "ms", value: uiResponseValue, scale: scaleUI},
			},
			graph: &overlayGraph{metric: metricLatency, scale: scaleLatency, floorMax: 30},
		},
		{
			title: "GPU", accent: accentGPU,
			items: []overlayItem{
				{label: "", width: 4, unit: "%", value: metricValue(metricGPULoad, "%.0f"), scale: scaleLoad},
				{label: "", width: 3, unit: "°C", value: metricValue(metricGPUTemperature, "%.0f"), scale: scaleGPUTemp},
				{label: "", width: 5, unit: "GHz", value: limitedClockValue(metricGPUClock, metricGPUPower, scaleGPUPower), scale: scaleGPUPower},
				{label: "VRAM", width: 9, unit: "GB", value: usageValue(metricVRAMUsed, func(model *overlayModel) float64 { return model.vramTotalMB }, 1024, "%.1f/%.0f"), scale: scaleMemory},
			},
			graph: &overlayGraph{metric: metricGPULoad, scale: scaleLoad, fixedMax: 100},
		},
		{
			title: "CPU", accent: accentCPU,
			items: []overlayItem{
				{label: "", width: 4, unit: "%", value: metricValue(metricCPULoad, "%.0f"), scale: scaleLoad},
				{label: "CORE", width: 4, unit: "%", value: metricValue(metricCPUMaxCore, "%.0f"), scale: scaleCoreLoad},
				{label: "", width: 5, unit: "GHz", value: limitedClockValue(metricCPUClock, metricCPULimit, scaleCPULimit), scale: scaleCPULimit},
				{label: "", width: 3, unit: "°C", value: metricValue(metricCPUTemperature, "%.0f"), scale: scaleCPUTemp},
				{label: "", width: 3, unit: "W", value: metricValue(metricCPUPower, "%.0f"), scale: neutralHeat},
				{label: "LIM", width: 4, value: cpuLimitUseValue, scale: scaleLimitUse},
			},
			graph: &overlayGraph{metric: metricCPUMaxCore, scale: scaleCoreLoad, fixedMax: 100},
		},
		{
			title: "SYSTEM", accent: accentSystem,
			items: []overlayItem{
				{label: "DPC", width: 4, unit: "%", value: metricValue(metricDPC, "%.1f"), scale: scaleDPC},
				{label: "WAKE", width: 5, unit: "ms", value: latestMetricValue(metricWake, "%.2f"), scale: scaleWake},
			},
			graph: &overlayGraph{metric: metricWake, scale: scaleWake, floorMax: 2},
		},
		{
			title: "MEMORY", accent: accentMemory,
			items: []overlayItem{
				{label: "RAM", width: 10, unit: "GB", value: usageValue(metricMemoryUsed, func(model *overlayModel) float64 { return model.memoryTotalGB }, 1, "%.1f/%.0f"), scale: scaleMemory},
				{label: "READ", width: 5, unit: "/s", value: metricValue(metricHardFaults, "%.0f"), scale: scaleHardFaults},
			},
		},
		{
			title: "NETWORK", accent: accentNetwork,
			items: []overlayItem{
				{label: "↓", width: 7, value: byteRateValue(metricNetworkReceive, bytesPerMegabit), scale: neutralHeat},
				{label: "↑", width: 7, unit: "/s", value: byteRateValue(metricNetworkTransmit, bytesPerMegabit), scale: neutralHeat},
				{label: rttLabel, width: 5, unit: "ms", value: metricValue(metricRTT, "%.1f"), scale: scaleRTT},
				{label: "DEV", width: 4, value: metricValue(metricJitter, "%.1f"), scale: scaleJitter},
				{label: "RETX", width: 4, unit: "%", value: metricValue(metricLoss, "%.1f"), scale: scaleLoss},
			},
			graph: &overlayGraph{metric: metricRTT, scale: scaleRTT, floorMax: 50},
		},
		{
			title: "DISK", accent: accentDisk,
			items: []overlayItem{
				{label: "R", width: 7, value: byteRateValue(metricDiskRead, bytesPerDecimalMegabyte), scale: neutralHeat},
				{label: "W", width: 7, unit: "/s", value: byteRateValue(metricDiskWrite, bytesPerDecimalMegabyte), scale: neutralHeat},
				{label: "LAT", width: 5, value: metricValue(metricDiskReadLatency, "%.2f"), scale: scaleDiskLatncy},
				{label: "/", width: 5, unit: "ms", value: metricValue(metricDiskWriteLatency, "%.2f"), scale: scaleDiskLatncy},
			},
			graph: &overlayGraph{metric: metricDiskLatency, scale: scaleDiskLatncy, floorMax: 10},
		},
	}
}

// spans renders a panel's value line as fixed-width colored text segments.
func (p overlayPanel) spans(model *overlayModel) []textSpan {
	var result []textSpan
	for index, item := range p.items {
		if index > 0 {
			result = append(result, textSpan{text: "  "})
		}
		if item.label != "" {
			result = append(result, textSpan{text: item.label + " ", color: colorLabel})
		}
		text, heatInput, available := item.value(model)
		color := item.scale.color(heatInput, available, colorNeutral)
		if item.color != nil && available {
			color = item.color(model)
		}
		result = append(result, textSpan{
			text:  fmt.Sprintf("%*s", item.width, text),
			color: color,
		})
		if item.unit != "" {
			result = append(result, textSpan{text: item.unit, color: colorLabel})
		}
	}
	return result
}

func spanCharacters(spans []textSpan) int {
	var count int
	for _, span := range spans {
		count += len([]rune(span.text))
	}
	return count
}

// graphRange returns the vertical maximum for a graph's visible samples.
func (g overlayGraph) graphRange(samples []float64) float64 {
	if g.fixedMax > 0 {
		return g.fixedMax
	}
	maximum := g.floorMax
	for _, sample := range samples {
		if !math.IsNaN(sample) && sample > maximum {
			maximum = sample
		}
	}
	return maximum * 1.1
}

type overlayRenderer struct {
	titleFont      uintptr
	valueFont      uintptr
	characterWidth int32
	pens           map[uint32]uintptr
	brushes        map[uint32]uintptr
}

func (r *overlayRenderer) ensureResources(deviceContext uintptr) {
	if r.valueFont == 0 {
		r.valueFont = newFont("Consolas", 15, 400)
		r.titleFont = newFont("Segoe UI", 12, 700)
		r.pens = make(map[uint32]uintptr)
		r.brushes = make(map[uint32]uintptr)
	}
	if r.characterWidth == 0 {
		previous, _, _ := selectObject.Call(deviceContext, r.valueFont)
		r.characterWidth = textWidth(deviceContext, "0")
		selectObject.Call(deviceContext, previous)
	}
}

func newFont(face string, height int32, weight int32) uintptr {
	faceName, _ := syscall.UTF16PtrFromString(face)
	font, _, _ := createFont.Call(
		uintptr(-height), 0, 0, 0, uintptr(weight),
		0, 0, 0, 1, 0, 0, 5, 0,
		uintptr(unsafe.Pointer(faceName)),
	)
	return font
}

func (r *overlayRenderer) pen(color uint32) uintptr {
	if pen, ok := r.pens[color]; ok {
		return pen
	}
	pen, _, _ := createPen.Call(0, 2, uintptr(color))
	r.pens[color] = pen
	return pen
}

func (r *overlayRenderer) brush(color uint32) uintptr {
	if brush, ok := r.brushes[color]; ok {
		return brush
	}
	brush, _, _ := createSolidBrush.Call(uintptr(color))
	r.brushes[color] = brush
	return brush
}

func (r *overlayRenderer) close() {
	for _, handle := range []uintptr{r.titleFont, r.valueFont} {
		if handle != 0 {
			deleteObject.Call(handle)
		}
	}
	for _, pen := range r.pens {
		deleteObject.Call(pen)
	}
	for _, brush := range r.brushes {
		deleteObject.Call(brush)
	}
	*r = overlayRenderer{}
}

func textWidth(deviceContext uintptr, text string) int32 {
	encoded := utf16Text(text)
	if len(encoded) == 0 {
		return 0
	}
	var size struct{ cx, cy int32 }
	getTextExtentPoint32.Call(deviceContext, uintptr(unsafe.Pointer(&encoded[0])), uintptr(len(encoded)), uintptr(unsafe.Pointer(&size)))
	return size.cx
}

func utf16Text(text string) []uint16 {
	encoded, _ := syscall.UTF16FromString(text)
	return encoded[:len(encoded)-1]
}

func drawText(deviceContext uintptr, x, y int32, text string, color uint32) {
	encoded := utf16Text(text)
	if len(encoded) == 0 {
		return
	}
	setTextColor.Call(deviceContext, uintptr(color))
	textOut.Call(deviceContext, uintptr(x), uintptr(y), uintptr(unsafe.Pointer(&encoded[0])), uintptr(len(encoded)))
}

func (r *overlayRenderer) fill(deviceContext uintptr, left, top, right, bottom int32, color uint32) {
	area := rectangle{left: left, top: top, right: right, bottom: bottom}
	fillRect.Call(deviceContext, uintptr(unsafe.Pointer(&area)), r.brush(color))
}

func (r *overlayRenderer) render(deviceContext uintptr, width, height int32, model *overlayModel) {
	r.ensureResources(deviceContext)
	r.fill(deviceContext, 0, 0, width, height, transparencyKey)
	setBkMode.Call(deviceContext, 1)
	previousFont, _, _ := selectObject.Call(deviceContext, r.valueFont)
	defer selectObject.Call(deviceContext, previousFont)

	x := int32(panelGap)
	for _, panel := range overlayPanels(model) {
		spans := panel.spans(model)
		selectObject.Call(deviceContext, r.titleFont)
		titleWidth := textWidth(deviceContext, panel.title)
		valuesWidth := int32(spanCharacters(spans)) * r.characterWidth
		contentWidth := valuesWidth
		if panel.graph != nil && titleWidth+elementGap+minimumGraphPx > contentWidth {
			contentWidth = titleWidth + elementGap + minimumGraphPx
		}
		panelWidth := accentWidth + panelPadding*2 + contentWidth
		if x+panelWidth > width {
			break
		}
		top := int32(panelTop)
		r.fill(deviceContext, x, top, x+panelWidth, top+panelHeight, colorPanel)
		r.fill(deviceContext, x, top, x+accentWidth, top+panelHeight, panel.accent)
		contentLeft := x + accentWidth + panelPadding

		drawText(deviceContext, contentLeft, top+titleTop, panel.title, panel.accent)
		if panel.graph != nil {
			graphLeft := contentLeft + titleWidth + elementGap
			r.drawGraph(deviceContext, *panel.graph, model, graphLeft, top+graphTop, contentLeft+contentWidth-graphLeft, panel.accent)
		}

		selectObject.Call(deviceContext, r.valueFont)
		spanX := contentLeft
		for _, span := range spans {
			drawText(deviceContext, spanX, top+valuesTop, span.text, span.color)
			spanX += int32(len([]rune(span.text))) * r.characterWidth
		}
		x += panelWidth + panelGap
	}
}

func (r *overlayRenderer) drawGraph(deviceContext uintptr, graph overlayGraph, model *overlayModel, left, top, width int32, accent uint32) {
	bottom := top + graphHeight
	r.fill(deviceContext, left, top, left+width, bottom, colorGraph)
	r.fill(deviceContext, left, top+graphHeight/2, left+width, top+graphHeight/2+1, colorGridLine)

	samples := model.history[graph.metric].ordered()
	if len(samples) < 2 {
		return
	}
	maximum := graph.graphRange(samples)
	if maximum <= 0 {
		return
	}
	step := float64(width-1) / float64(historySamples-1)
	offset := historySamples - len(samples)
	pointAt := func(index int) (int32, int32) {
		value := math.Max(0, math.Min(samples[index], maximum))
		pointX := left + int32(math.Round(float64(index+offset)*step))
		pointY := bottom - 1 - int32(math.Round(value/maximum*float64(graphHeight-2)))
		return pointX, pointY
	}
	previousPen, _, _ := selectObject.Call(deviceContext, r.pen(accent))
	defer selectObject.Call(deviceContext, previousPen)
	for index := 1; index < len(samples); index++ {
		if math.IsNaN(samples[index-1]) || math.IsNaN(samples[index]) {
			continue
		}
		color := accent
		if graph.scale.enabled {
			color = heatColor(graph.scale.level(samples[index]))
		}
		selectObject.Call(deviceContext, r.pen(color))
		fromX, fromY := pointAt(index - 1)
		toX, toY := pointAt(index)
		moveToEx.Call(deviceContext, uintptr(fromX), uintptr(fromY), 0)
		lineTo.Call(deviceContext, uintptr(toX), uintptr(toY))
	}
}

func paintOverlay(windowHandle uintptr) {
	var ps paintStruct
	windowDC, _, _ := beginPaint.Call(windowHandle, uintptr(unsafe.Pointer(&ps)))
	defer endPaint.Call(windowHandle, uintptr(unsafe.Pointer(&ps)))

	var client rectangle
	getClientRect.Call(windowHandle, uintptr(unsafe.Pointer(&client)))
	width, height := client.right-client.left, client.bottom-client.top
	memoryDC, _, _ := createCompatibleDC.Call(windowDC)
	if memoryDC == 0 {
		return
	}
	defer deleteDC.Call(memoryDC)
	bitmap, _, _ := createCompatibleBitmap.Call(windowDC, uintptr(width), uintptr(height))
	if bitmap == 0 {
		return
	}
	defer deleteObject.Call(bitmap)
	previousBitmap, _, _ := selectObject.Call(memoryDC, bitmap)
	defer selectObject.Call(memoryDC, previousBitmap)

	state.renderer.render(memoryDC, width, height, &state.model)
	const sourceCopy = 0x00CC0020
	bitBlt.Call(windowDC, 0, 0, uintptr(width), uintptr(height), memoryDC, 0, 0, sourceCopy)
}

// cpuBoardUnlimitedThreshold: AMD SMU reports 1000 W/A when PBO uses
// motherboard limits, meaning no practical firmware power cap.
const cpuBoardUnlimitedThreshold = 999

// cpuPowerLimitUse returns the highest PPT/TDC/EDC utilization against a
// real (non-board-unlimited) limit. open is true when every limit is unlimited.
func cpuPowerLimitUse(sensors telemetrySnapshot) (percent float64, open bool, ok bool) {
	if !sensors.CpuPowerLimitsOK {
		return 0, false, false
	}
	pairs := [][2]float64{
		{sensors.CpuPPTWatts, sensors.CpuPPTLimitWatts},
		{sensors.CpuTDCAmps, sensors.CpuTDCLimitAmps},
		{sensors.CpuEDCAmps, sensors.CpuEDCLimitAmps},
	}
	limited := false
	for _, pair := range pairs {
		value, limit := pair[0], pair[1]
		if limit <= 0 || limit >= cpuBoardUnlimitedThreshold {
			continue
		}
		limited = true
		percent = math.Max(percent, value/limit*100)
	}
	if !limited {
		return 0, true, false
	}
	return percent, false, true
}

func cpuLimitUseValue(model *overlayModel) (string, float64, bool) {
	value, ok := model.displayValue(metricCPULimitUse)
	if !ok {
		if model.cpuLimitsOpen {
			return "PBO", 0, false
		}
		return "--", 0, false
	}
	return fmt.Sprintf("%.0f%%", value), value, true
}
