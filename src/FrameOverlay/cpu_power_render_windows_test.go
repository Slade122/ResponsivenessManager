package main

import (
	"math"
	"testing"
)

func TestCPUPowerLimitUse(t *testing.T) {
	unlimited := telemetrySnapshot{CpuPowerLimitsOK: true, CpuPPTWatts: 95, CpuPPTLimitWatts: 1000.00006,
		CpuTDCAmps: 44, CpuTDCLimitAmps: 1000, CpuEDCAmps: 58, CpuEDCLimitAmps: 1000}
	if _, open, ok := cpuPowerLimitUse(unlimited); ok || !open {
		t.Fatalf("PBO board limits must report open, got ok=%v open=%v", ok, open)
	}
	limited := telemetrySnapshot{CpuPowerLimitsOK: true, CpuPPTWatts: 150, CpuPPTLimitWatts: 200,
		CpuTDCAmps: 152, CpuTDCLimitAmps: 160, CpuEDCAmps: 58, CpuEDCLimitAmps: 1000}
	percent, open, ok := cpuPowerLimitUse(limited)
	if !ok || open || math.Abs(percent-95) > 1e-9 {
		t.Fatalf("limit use = %v open=%v ok=%v", percent, open, ok)
	}
	if _, open, ok := cpuPowerLimitUse(telemetrySnapshot{}); ok || open {
		t.Fatal("missing limits must be unavailable, not open")
	}
}
