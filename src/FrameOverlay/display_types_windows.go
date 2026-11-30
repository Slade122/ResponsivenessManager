//go:build windows

package main

const (
	boundGPU          = "GPU"
	boundCPU          = "CPU"
	sourcePCLatency   = "PC latency"
	sourceInputPhoton = "Input to photon"
)

type boardFanReading struct {
	Name string  `json:"name"`
	RPM  float64 `json:"rpm"`
}

type boardVoltageReading struct {
	Name  string  `json:"name"`
	Volts float64 `json:"volts"`
}

type frameStats struct {
	OnePercentLowFPS       float64
	OnePercentLowAvailable bool
	BatchWorstFrameMS      float64
	BatchWorstAvailable    bool
	Hitches                int
	HitchesAvailable       bool
	CPUBusyMS              float64
	CPUBusyAvailable       bool
	GPUBusyMS              float64
	GPUBusyAvailable       bool
	Bound                  string
}

type frameMetricsSnapshot struct {
	frameStats
	FPS                   float64
	FPSAvailable          bool
	CPUFrameTimeMS        float64
	CPUFrameTimeAvailable bool
	GPUFrameTimeMS        float64
	GPUFrameTimeAvailable bool
	PCLatencyMS           float64
	PCLatencyAvailable    bool
	InputToPhotonMS       float64
	InputToPhotonOK       bool
	LatencyMS             float64
	LatencyAvailable      bool
	LatencySource         string
	Status                string
	ProcessID             uint32
	SwapChain             uint64
	PacingSource          string
	LatencyAgeMS          float64
	LatencyCaptureQPC     uint64
	SampleAgeMS           float64
}

type networkFlowKey struct {
	pid       uint32
	protocol  string
	localIP   string
	localPort uint16
	peerIP    string
	peerPort  uint16
}

type networkFlowSnapshot struct {
	ProcessID        uint32
	ReceiveMbps      float64
	TransmitMbps     float64
	Available        bool
	Peer             string
	Local            string
	Protocol         string
	Port             uint16
	LocalPort        uint16
	PeerRTTMS        float64
	PeerRTTAvailable bool
	PeerRTTSource    string
	PeerRTTStatus    string
	PeerJitterMS     float64
	PeerJitterOK     bool
	PeerLossPercent  float64
	PeerLossOK       bool
	Status           string
	LostEvents       uint64
}
