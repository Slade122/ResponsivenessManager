package main

import (
	"testing"
)

func TestStartHidden(t *testing.T) {
	for _, test := range []struct {
		name      string
		arguments []string
		want      bool
	}{
		{name: "normal launch"},
		{name: "telemetry only", arguments: []string{"--hidden"}, want: true},
		{name: "exact flag", arguments: []string{"--hidden=false"}},
	} {
		t.Run(test.name, func(t *testing.T) {
			if got := startHidden(test.arguments); got != test.want {
				t.Fatalf("startHidden(%v) = %t, want %t", test.arguments, got, test.want)
			}
		})
	}
}
