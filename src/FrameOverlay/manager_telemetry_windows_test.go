//go:build windows

package main

import (
	"fmt"
	"os"
	"strings"
	"testing"
	"time"
)

func TestDecodeManagerTelemetryProtocolAndMissingAvailability(t *testing.T) {
	line := []byte(`{"protocolVersion":1,"source":"Responsiveness Manager native collectors","snapshotUptimeMs":9000,"cpuLoadPercent":42}`)
	snapshot, err := decodeManagerTelemetry(line, 10000)
	if err != nil {
		t.Fatalf("decode valid telemetry: %v", err)
	}
	if snapshot.CpuLoadPercent != 42 || snapshot.CpuLoadAvailable {
		t.Fatalf("missing availability flag was not left false: %+v", snapshot)
	}
	if snapshot.GpuLoadAvailable || snapshot.FPSAvailable || snapshot.NetworkAvailable {
		t.Fatalf("omitted availability fields must remain false: %+v", snapshot)
	}

	for _, test := range []struct {
		name string
		line string
		now  uint64
	}{
		{name: "wrong version", line: `{"protocolVersion":2,"source":"Responsiveness Manager native collectors","snapshotUptimeMs":9000}`, now: 10000},
		{name: "wrong source", line: `{"protocolVersion":1,"source":"FrameOverlay","snapshotUptimeMs":9000}`, now: 10000},
		{name: "zero timestamp", line: `{"protocolVersion":1,"source":"Responsiveness Manager native collectors","snapshotUptimeMs":0}`, now: 10000},
		{name: "future timestamp", line: `{"protocolVersion":1,"source":"Responsiveness Manager native collectors","snapshotUptimeMs":10001}`, now: 10000},
		{name: "stale timestamp", line: `{"protocolVersion":1,"source":"Responsiveness Manager native collectors","snapshotUptimeMs":7000}`, now: 10000},
	} {
		t.Run(test.name, func(t *testing.T) {
			if _, err := decodeManagerTelemetry([]byte(test.line), test.now); err == nil {
				t.Fatal("decode accepted invalid envelope")
			}
		})
	}
}

func TestManagerPublisherContract(t *testing.T) {
	path := os.Getenv("FRAMEOVERLAY_CONTRACT_FIXTURE")
	if path == "" {
		t.Skip("set FRAMEOVERLAY_CONTRACT_FIXTURE to a manager publisher fixture")
	}
	line, err := os.ReadFile(path)
	if err != nil {
		t.Fatal(err)
	}
	snapshot, err := decodeManagerTelemetry(line, 10000)
	if err != nil {
		t.Fatalf("decode manager publisher output: %v", err)
	}
	if snapshot.GPUAdapterLUID != 2 || !snapshot.MemoryAvailable || snapshot.MemoryUsedGB != 12 {
		t.Fatalf("unexpected manager publisher output: %+v", snapshot)
	}
	model := overlayModel{}
	model.record(snapshot, frameSnapshotFromManager(snapshot), flowSnapshotFromManager(snapshot))
	if value, ok := model.latestValue(metricMemoryUsed); !ok || value != 12 {
		t.Fatalf("manager memory not displayed: %v/%v", value, ok)
	}
}

func TestManagerTelemetryFeedsDisplayWithoutLocalCollectors(t *testing.T) {
	line := []byte(`{"protocolVersion":1,"source":"Responsiveness Manager native collectors","snapshotUptimeMs":9000,"cpuLoadPercent":42,"cpuLoadAvailable":true,"fps":120,"fpsAvailable":true,"frameProcessId":7,"peerRttMs":18,"peerRttAvailable":true,"networkFlowProcessId":7,"networkFlowPeer":"192.0.2.1"}`)
	snapshot, err := decodeManagerTelemetry(line, 10000)
	if err != nil {
		t.Fatal(err)
	}
	model := overlayModel{}
	model.record(snapshot, frameSnapshotFromManager(snapshot), flowSnapshotFromManager(snapshot))
	for metric, expected := range map[metricID]float64{metricCPULoad: 42, metricFPS: 120, metricRTT: 18} {
		if value, ok := model.latestValue(metric); !ok || value != expected {
			t.Fatalf("metric %d = %v/%v, want %v", metric, value, ok, expected)
		}
	}
}

func TestManagerTelemetryStateInvalidatesStaleAndDisconnectedData(t *testing.T) {
	state := newManagerTelemetryState()
	if _, status, available := state.current(10000); available || status != managerStatusUnavailable {
		t.Fatalf("initial state = (%q, %t), want unavailable", status, available)
	}
	state.accept(telemetrySnapshot{
		SnapshotUptimeMS: 10000,
		CpuLoadPercent:   75,
		CpuLoadAvailable: true,
	})
	if snapshot, _, available := state.current(12999); !available || snapshot.CpuLoadPercent != 75 {
		t.Fatalf("fresh sample = (%+v, %t)", snapshot, available)
	}
	if snapshot, status, available := state.current(13000); available || status != managerStatusStale || snapshot.CpuLoadAvailable {
		t.Fatalf("stale sample = (%+v, %q, %t)", snapshot, status, available)
	}
	state.accept(telemetrySnapshot{SnapshotUptimeMS: 14000, CpuLoadAvailable: true})
	state.disconnected()
	if snapshot, status, available := state.current(14001); available || status != managerStatusDisconnected || snapshot.CpuLoadAvailable {
		t.Fatalf("disconnected sample = (%+v, %q, %t)", snapshot, status, available)
	}
}

func TestNoDataRenderingShowsManagerStatusAndUnavailableMetrics(t *testing.T) {
	var model overlayModel
	model.managerStatus = managerStatusUnavailable
	panels := overlayPanels(&model)
	if panels[0].title != "FRAME · RM UNAVAILABLE" {
		t.Fatalf("frame title = %q", panels[0].title)
	}
	for _, panel := range panels {
		for _, item := range panel.items {
			if text, _, available := item.value(&model); available || text != "--" {
				t.Errorf("%s %s rendered as %q (available=%t) without telemetry", panel.title, item.label, text, available)
			}
		}
	}
	var spans strings.Builder
	for _, span := range panels[0].spans(&model) {
		spans.WriteString(span.text)
	}
	if !strings.Contains(spans.String(), "--") {
		t.Fatalf("no-data frame spans = %q", spans.String())
	}
}

func TestManagerMessageLimit(t *testing.T) {
	line := []byte(fmt.Sprintf(`{"protocolVersion":1,"source":"Responsiveness Manager native collectors","snapshotUptimeMs":9000,"padding":%q}`, strings.Repeat("x", managerMaximumMessage)))
	if _, err := decodeManagerTelemetry(line, 10000); err == nil {
		t.Fatal("decode accepted oversized message")
	}
}

func TestLiveManagerTelemetryPipe(t *testing.T) {
	if os.Getenv("FRAMEOVERLAY_TEST_MANAGER_PIPE") != "1" {
		t.Skip("set FRAMEOVERLAY_TEST_MANAGER_PIPE=1 to connect to the running manager")
	}

	connectDeadline := time.Now().Add(5 * time.Second)
	var pipe uintptr
	for {
		handle, err := openManagerPipe()
		if err == nil {
			pipe = handle
			break
		}
		if time.Now().After(connectDeadline) {
			t.Fatalf("connect to running manager pipe: %v", err)
		}
		time.Sleep(100 * time.Millisecond)
	}
	defer managerCloseHandle.Call(pipe)

	stop := make(chan struct{})
	reader := managerPipeLineReader{handle: pipe, stop: stop}
	type readResult struct {
		line []byte
		err  error
	}
	resultChannel := make(chan readResult, 1)
	go func() {
		line, err := reader.readLine()
		resultChannel <- readResult{line: line, err: err}
	}()

	select {
	case result := <-resultChannel:
		if result.err != nil {
			t.Fatalf("read live manager telemetry: %v", result.err)
		}
		snapshot, err := decodeManagerTelemetry(result.line, managerCurrentUptime())
		if err != nil {
			t.Fatalf("validate live manager telemetry: %v", err)
		}
		if snapshot.SnapshotUptimeMS == 0 {
			t.Fatal("live manager snapshot has no uptime")
		}
	case <-time.After(5 * time.Second):
		close(stop)
		<-resultChannel
		t.Fatal("timed out waiting for live manager telemetry")
	}
}
