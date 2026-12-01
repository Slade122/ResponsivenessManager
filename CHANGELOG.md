# Changelog

## 1.1.0 - 2026-12-01

### Refresh timing, clearer verdicts, and telemetry reliability

This update makes live monitoring more consistent and keeps verdicts focused on
measured responsiveness problems rather than background activity alone.

### Added

- Choose a live calculation interval of **250 ms, 500 ms, 1 second, or 2 seconds**
  in Settings. The default remains 1 second.
- Verdicts use a **five-second evidence window and paced headline updates**, preserving
  brief impactful stalls without rapidly cycling headlines. Unresponsive-window
  detection can update the verdict immediately.
- Response and CPU-wait findings compare current measurements with a recent
  baseline, helping distinguish a meaningful deviation from normal behavior.

### Improved and fixed

- Reduced noisy DPC/ISR findings. Interrupt activity alone no longer establishes
  that an app is slow or that a particular driver caused a slowdown.
- Aligned CPU-ready waits, driver/filter activity, I/O rates, and recording
  calculations with their actual measurement windows across all refresh settings.
- Prevented queued samples and old verdicts from appearing under a newly selected
  target. Improved repeated pinning, unpinning, and exited-process handling.
- Corrected graph hover alignment and pause/resume handling. UI updates retain
  ordered history while coalescing rendering; any queue overflow is disclosed.
- Improved GPU counter recovery and sensor selection, keeping unavailable
  measurements distinct from genuine zero readings.
- Corrected GPU device-creation counts in recordings and improved Defender
  capture boundaries, limits, and incomplete-evidence warnings.
- Distinguished historical trace loss from newly observed loss in network health
  and status text. Unknown loss counters are no longer displayed as known zeroes.

Some sensors and safety controls retain their own update intervals. ETW
CPU-ready-wait readings still use one-second event-time windows, delayed about
2-3 seconds to allow trace delivery; a faster refresh does not remove that delay.
The calculation interval cannot be changed during a session or Defender recording.

Requirements are unchanged: Windows x64 and the
[Microsoft .NET 11 Desktop Runtime](https://dotnet.microsoft.com/download/dotnet/11.0).
Windows App SDK is included. Binaries are unsigned; automatic updates require an
administrator-protected installation folder.
