# Responsiveness Manager

A Windows app for monitoring system activity and investigating responsiveness.

- View processes, CPU, memory, GPU, storage, network, drivers, and events.
- Record and compare sessions, and inspect startup activity.
- Optional fan, lighting, Defender, and FrameOverlay controls.

## Requirements

- Windows x64
- [.NET 11 Desktop Runtime](https://dotnet.microsoft.com/en-us/download/dotnet/11.0)
- Administrator access

## Install

Download the Windows x64 ZIP from [Releases](https://github.com/Slade122/ResponsivenessManager/releases)
when available. Extract it to a dedicated folder such as
`C:\Program Files\ResponsivenessManager`, then run `ResponsivenessManager.exe`.
The app is unsigned, so Windows may display a warning.

## Build

Install the .NET 11 SDK and Windows development tools, then run:

```powershell
dotnet publish src\ResponsivenessManager -p:PublishProfile=win-x64
```

## License

[MIT](LICENSE). The bundled PawnIO module is separately licensed under
LGPL-2.1-or-later; its notice and source are included.
