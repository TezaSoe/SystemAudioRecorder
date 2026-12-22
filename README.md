# SystemAudioRecording

Status: in development. No release yet.

| Platform | Capture backend |
| --- | --- |
| macOS 14.2 or later | Implemented, tested on an Intel Mac |
| Linux (PulseAudio / PipeWire) | Implemented, manual test on real hardware pending |
| Windows | Planned |
CI: build and tests run on Linux, Windows and macOS.

Timing-sensitive tests must not be skipped or retried; if one fails intermittently, find the root cause (see PR for fix/flaky-tests).
