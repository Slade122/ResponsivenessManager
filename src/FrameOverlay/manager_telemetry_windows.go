//go:build windows

package main

import (
	"bytes"
	"encoding/json"
	"errors"
	"fmt"
	"sync"
	"syscall"
	"time"
	"unsafe"
)

const (
	managerPipeName        = `\\.\pipe\ResponsivenessManager.Telemetry`
	managerSource          = "Responsiveness Manager native collectors"
	managerProtocolVersion = 1
	managerMaximumMessage  = 1 << 20
	managerMaximumAgeMS    = 3000
	managerReconnectDelay  = 250 * time.Millisecond
	managerMaximumDelay    = 2 * time.Second

	managerGenericRead      = 0x80000000
	managerOpenExisting     = 3
	managerFlagOverlapped   = 0x40000000
	managerErrorIOPending   = 997
	managerWaitObject       = 0
	managerWaitTimeout      = 258
	managerWaitFailed       = 0xFFFFFFFF
	managerWaitInfinite     = 0xFFFFFFFF
	managerReadBufferSize   = 4096
	managerReadPollInterval = 100
)

var (
	managerCreateFile          = kernel.NewProc("CreateFileW")
	managerCreateEvent         = kernel.NewProc("CreateEventW")
	managerWaitForSingleObject = kernel.NewProc("WaitForSingleObject")
	managerGetOverlappedResult = kernel.NewProc("GetOverlappedResult")
	managerCancelIoEx          = kernel.NewProc("CancelIoEx")
	managerCloseHandle         = kernel.NewProc("CloseHandle")
	managerReadFile            = kernel.NewProc("ReadFile")
	managerUptime              = kernel.NewProc("GetTickCount64")
)

type managerTelemetryMessage struct {
	ProtocolVersion int    `json:"protocolVersion"`
	Source          string `json:"source"`
	telemetrySnapshot
}

type managerOverlapped struct {
	internal     uintptr
	internalHigh uintptr
	offset       uint32
	offsetHigh   uint32
	event        uintptr
}

type managerTelemetryState struct {
	mutex         sync.RWMutex
	snapshot      telemetrySnapshot
	connected     bool
	everConnected bool
	status        string
}

type managerTelemetryClient struct {
	state     *managerTelemetryState
	stop      chan struct{}
	done      chan struct{}
	closeOnce sync.Once
}

func newManagerTelemetryState() managerTelemetryState {
	return managerTelemetryState{status: managerStatusUnavailable}
}

func (s *managerTelemetryState) accept(snapshot telemetrySnapshot) {
	s.mutex.Lock()
	s.snapshot = snapshot
	s.connected = true
	s.everConnected = true
	s.status = ""
	s.mutex.Unlock()
}

func (s *managerTelemetryState) disconnected() {
	s.mutex.Lock()
	s.snapshot = telemetrySnapshot{}
	s.connected = false
	if s.everConnected {
		s.status = managerStatusDisconnected
	} else {
		s.status = managerStatusUnavailable
	}
	s.mutex.Unlock()
}

func (s *managerTelemetryState) current(uptimeMS uint64) (telemetrySnapshot, string, bool) {
	s.mutex.Lock()
	defer s.mutex.Unlock()
	if s.connected {
		switch {
		case s.snapshot.SnapshotUptimeMS == 0:
			s.snapshot = telemetrySnapshot{}
			s.connected = false
			s.status = managerStatusStale
		case s.snapshot.SnapshotUptimeMS > uptimeMS:
			s.snapshot = telemetrySnapshot{}
			s.connected = false
			s.status = managerStatusStale
		case uptimeMS-s.snapshot.SnapshotUptimeMS >= managerMaximumAgeMS:
			s.snapshot = telemetrySnapshot{}
			s.connected = false
			s.status = managerStatusStale
		}
	}
	if !s.connected {
		return telemetrySnapshot{}, s.status, false
	}
	return s.snapshot, "", true
}

func newManagerTelemetryClient(state *managerTelemetryState) *managerTelemetryClient {
	return &managerTelemetryClient{
		state: state,
		stop:  make(chan struct{}),
		done:  make(chan struct{}),
	}
}

func (c *managerTelemetryClient) start() {
	go c.run()
}

func (c *managerTelemetryClient) close() {
	c.closeOnce.Do(func() { close(c.stop) })
	<-c.done
}

func (c *managerTelemetryClient) run() {
	defer close(c.done)
	delay := managerReconnectDelay
	for {
		if isManagerClientStopped(c.stop) {
			return
		}
		pipe, err := openManagerPipe()
		if err != nil {
			c.state.disconnected()
			if !waitManagerReconnect(c.stop, delay) {
				return
			}
			delay = nextManagerReconnectDelay(delay)
			continue
		}

		reader := managerPipeLineReader{handle: pipe, stop: c.stop}
		receivedValidSnapshot := false
		for {
			line, readErr := reader.readLine()
			if readErr != nil {
				break
			}
			snapshot, decodeErr := decodeManagerTelemetry(line, managerCurrentUptime())
			if decodeErr != nil {
				break
			}
			c.state.accept(snapshot)
			receivedValidSnapshot = true
			delay = managerReconnectDelay
		}
		managerCloseHandle.Call(pipe)
		c.state.disconnected()
		if isManagerClientStopped(c.stop) {
			return
		}
		if receivedValidSnapshot {
			delay = managerReconnectDelay
		}
		if !waitManagerReconnect(c.stop, delay) {
			return
		}
		delay = nextManagerReconnectDelay(delay)
	}
}

func openManagerPipe() (uintptr, error) {
	path, err := syscall.UTF16PtrFromString(managerPipeName)
	if err != nil {
		return 0, err
	}
	handle, _, callErr := managerCreateFile.Call(
		uintptr(unsafe.Pointer(path)),
		managerGenericRead,
		0,
		0,
		managerOpenExisting,
		managerFlagOverlapped,
		0,
	)
	if handle == ^uintptr(0) {
		return 0, fmt.Errorf("open manager telemetry pipe: %w", callErr)
	}
	return handle, nil
}

func managerCurrentUptime() uint64 {
	uptime, _, _ := managerUptime.Call()
	return uint64(uptime)
}

func decodeManagerTelemetry(line []byte, nowUptimeMS uint64) (telemetrySnapshot, error) {
	if len(line) == 0 || len(line) > managerMaximumMessage {
		return telemetrySnapshot{}, errors.New("invalid manager telemetry message size")
	}
	var message managerTelemetryMessage
	if err := json.Unmarshal(line, &message); err != nil {
		return telemetrySnapshot{}, fmt.Errorf("decode manager telemetry: %w", err)
	}
	if message.ProtocolVersion != managerProtocolVersion {
		return telemetrySnapshot{}, fmt.Errorf("unsupported manager telemetry protocol version %d", message.ProtocolVersion)
	}
	if message.Source != managerSource {
		return telemetrySnapshot{}, fmt.Errorf("unexpected telemetry source %q", message.Source)
	}
	if message.SnapshotUptimeMS == 0 || message.SnapshotUptimeMS > nowUptimeMS ||
		nowUptimeMS-message.SnapshotUptimeMS >= managerMaximumAgeMS {
		return telemetrySnapshot{}, errors.New("manager telemetry snapshot timestamp is invalid or stale")
	}
	return message.telemetrySnapshot, nil
}

type managerPipeLineReader struct {
	handle  uintptr
	stop    <-chan struct{}
	pending []byte
}

func (r *managerPipeLineReader) readLine() ([]byte, error) {
	for {
		if newline := bytes.IndexByte(r.pending, '\n'); newline >= 0 {
			if newline > managerMaximumMessage {
				return nil, errors.New("manager telemetry message exceeds limit")
			}
			line := append([]byte(nil), r.pending[:newline]...)
			r.pending = r.pending[newline+1:]
			return bytes.TrimSuffix(line, []byte{'\r'}), nil
		}
		if len(r.pending) > managerMaximumMessage {
			return nil, errors.New("manager telemetry message exceeds limit")
		}
		chunk, err := readManagerPipeChunk(r.handle, r.stop)
		if err != nil {
			return nil, err
		}
		r.pending = append(r.pending, chunk...)
	}
}

func readManagerPipeChunk(handle uintptr, stop <-chan struct{}) ([]byte, error) {
	event, _, eventErr := managerCreateEvent.Call(0, 1, 0, 0)
	if event == 0 {
		return nil, fmt.Errorf("create telemetry read event: %w", eventErr)
	}
	defer managerCloseHandle.Call(event)

	buffer := make([]byte, managerReadBufferSize)
	overlapped := managerOverlapped{event: event}
	var bytesRead uint32
	result, _, readErr := managerReadFile.Call(
		handle,
		uintptr(unsafe.Pointer(&buffer[0])),
		uintptr(len(buffer)),
		uintptr(unsafe.Pointer(&bytesRead)),
		uintptr(unsafe.Pointer(&overlapped)),
	)
	if result != 0 {
		if bytesRead == 0 {
			return nil, errors.New("manager telemetry pipe closed")
		}
		return buffer[:bytesRead], nil
	}
	if errno, ok := readErr.(syscall.Errno); !ok || errno != managerErrorIOPending {
		return nil, fmt.Errorf("read manager telemetry pipe: %w", readErr)
	}

	for {
		if isManagerClientStopped(stop) {
			managerCancelIoEx.Call(handle, uintptr(unsafe.Pointer(&overlapped)))
			managerWaitForSingleObject.Call(event, managerWaitInfinite)
			managerGetOverlappedResult.Call(handle, uintptr(unsafe.Pointer(&overlapped)), uintptr(unsafe.Pointer(&bytesRead)), 0)
			return nil, errors.New("manager telemetry client stopped")
		}
		result, _, _ := managerWaitForSingleObject.Call(event, managerReadPollInterval)
		switch result {
		case managerWaitObject:
			completed, _, resultErr := managerGetOverlappedResult.Call(
				handle,
				uintptr(unsafe.Pointer(&overlapped)),
				uintptr(unsafe.Pointer(&bytesRead)),
				0,
			)
			if completed == 0 {
				return nil, fmt.Errorf("complete manager telemetry read: %w", resultErr)
			}
			if bytesRead == 0 {
				return nil, errors.New("manager telemetry pipe closed")
			}
			return buffer[:bytesRead], nil
		case managerWaitTimeout:
		case managerWaitFailed:
			return nil, errors.New("wait for manager telemetry read failed")
		default:
			return nil, fmt.Errorf("unexpected manager telemetry wait result 0x%x", result)
		}
	}
}

func waitManagerReconnect(stop <-chan struct{}, delay time.Duration) bool {
	timer := time.NewTimer(delay)
	defer timer.Stop()
	select {
	case <-stop:
		return false
	case <-timer.C:
		return true
	}
}

func nextManagerReconnectDelay(delay time.Duration) time.Duration {
	delay *= 2
	if delay > managerMaximumDelay {
		return managerMaximumDelay
	}
	return delay
}

func isManagerClientStopped(stop <-chan struct{}) bool {
	select {
	case <-stop:
		return true
	default:
		return false
	}
}

const (
	managerStatusUnavailable  = "RM UNAVAILABLE"
	managerStatusDisconnected = "RM DISCONNECTED"
	managerStatusStale        = "RM DATA STALE"
)

func frameSnapshotFromManager(snapshot telemetrySnapshot) frameMetricsSnapshot {
	return frameMetricsSnapshot{
		frameStats: frameStats{
			OnePercentLowFPS:       snapshot.OnePercentLowFPS,
			OnePercentLowAvailable: snapshot.OnePercentLowAvailable,
			BatchWorstFrameMS:      snapshot.WorstFrameMS,
			BatchWorstAvailable:    snapshot.WorstFrameAvailable,
			Hitches:                snapshot.Hitches,
			HitchesAvailable:       snapshot.HitchesAvailable,
			CPUBusyMS:              snapshot.CPUBusyMS,
			CPUBusyAvailable:       snapshot.CPUBusyAvailable,
			GPUBusyMS:              snapshot.GPUBusyMS,
			GPUBusyAvailable:       snapshot.GPUBusyAvailable,
			Bound:                  snapshot.Bound,
		},
		FPS:                   snapshot.FPS,
		FPSAvailable:          snapshot.FPSAvailable,
		CPUFrameTimeMS:        snapshot.CPUFrameTimeMS,
		CPUFrameTimeAvailable: snapshot.CPUFrameTimeAvailable,
		GPUFrameTimeMS:        snapshot.GPUFrameTimeMS,
		GPUFrameTimeAvailable: snapshot.GPUFrameTimeAvailable,
		PCLatencyMS:           snapshot.PCLatencyMS,
		PCLatencyAvailable:    snapshot.PCLatencyAvailable,
		InputToPhotonMS:       snapshot.InputToPhotonMS,
		InputToPhotonOK:       snapshot.InputToPhotonAvailable,
		LatencyMS:             snapshot.LatencyMS,
		LatencyAvailable:      snapshot.LatencyAvailable,
		LatencySource:         snapshot.LatencySource,
		Status:                snapshot.FrameMetricsStatus,
		ProcessID:             snapshot.FrameProcessID,
		SwapChain:             snapshot.FrameSwapChain,
		PacingSource:          snapshot.FramePacingSource,
		LatencyAgeMS:          snapshot.LatencyAgeMS,
		LatencyCaptureQPC:     snapshot.LatencyCaptureQPC,
		SampleAgeMS:           snapshot.FrameSampleAgeMS,
	}
}

func flowSnapshotFromManager(snapshot telemetrySnapshot) networkFlowSnapshot {
	return networkFlowSnapshot{
		ProcessID:        snapshot.NetworkFlowProcessID,
		ReceiveMbps:      snapshot.NetworkFlowReceiveMbps,
		TransmitMbps:     snapshot.NetworkFlowTransmitMbps,
		Available:        snapshot.NetworkFlowAvailable,
		Peer:             snapshot.NetworkFlowPeer,
		Local:            snapshot.NetworkFlowLocal,
		Protocol:         snapshot.NetworkFlowProtocol,
		Port:             snapshot.NetworkFlowPort,
		LocalPort:        snapshot.NetworkFlowLocalPort,
		PeerRTTMS:        snapshot.PeerRTTMS,
		PeerRTTAvailable: snapshot.PeerRTTAvailable,
		PeerRTTSource:    snapshot.PeerRTTSource,
		PeerRTTStatus:    snapshot.PeerRTTStatus,
		PeerJitterMS:     snapshot.PeerJitterMS,
		PeerJitterOK:     snapshot.PeerJitterAvailable,
		PeerLossPercent:  snapshot.PeerLossPercent,
		PeerLossOK:       snapshot.PeerLossAvailable,
		Status:           snapshot.NetworkFlowStatus,
		LostEvents:       snapshot.NetworkFlowLostEvents,
	}
}
