# System Audio Recorder

Status: version 1.0.0 for macOS is available. Linux and Windows are in development.

[Download the latest release](https://github.com/TezaSoe/SystemAudioRecorder/releases/latest). The release page explains how to install and open the app.

| Platform | Capture backend |
| --- | --- |
| macOS 14.2 or later | Implemented, tested on an Intel Mac |
| Linux (PulseAudio / PipeWire) | Implemented, manual test on real hardware pending |
| Windows | Planned |

CI: build and tests run on Linux, Windows and macOS.

Timing-sensitive tests must not be skipped or retried; if one fails intermittently, find the root cause (see PR for fix/flaky-tests).

## Build and test

Requires the .NET 10 SDK.

```bash
dotnet build SystemAudioRecorder.sln
dotnet test tests/TezaSoe.SystemAudioRecording.Core.Tests/TezaSoe.SystemAudioRecording.Core.Tests.csproj
```

Run each test project separately, as CI does.

The manual test steps for a real Mac are in [docs/MACOS_MANUAL_TEST.md](docs/MACOS_MANUAL_TEST.md).
