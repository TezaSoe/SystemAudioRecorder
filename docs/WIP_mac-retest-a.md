# WIP: Mac retest A1-A4 (branch `mini-code/mac-retest-a`)

## What A1-A4 changed
- A1 (`3c057fe`): disabled tap autostart; tap Start no longer blocks.
  Files: `native/macos/SarMacAudio.m`, `src/SystemAudioRecording.Audio.MacOS/CoreAudioTapSource.cs`,
  `src/SystemAudioRecording.Core/Recording/RecordingEngine.cs`.
- A2 (`a5a7852`): tap recreation retries, native session lifetime fix, sample-rate change handling.
  Files: `CoreAudioTapSource.cs`, `RecordingEngine.cs`, `src/SystemAudioRecording.Core/Audio/FakeAudioCaptureBackend.cs`,
  `tests/SystemAudioRecording.Core.Tests/RecoveryEngineTests.cs`, `tests/SystemAudioRecording.Core.Tests/TestHelpers.cs`.
- A3 (`d68c9fd`): microphone fallback on device changes via Core Audio device listener.
  Files: `native/macos/SarMacAudio.h`, `SarMacAudio.m`, `CoreAudioMicrophoneSource.cs`, `MacAudioNative.cs`,
  `MacDeviceChangeNotifier.cs`, `MacOsAudioCaptureBackend.cs`, `MicrophoneDeviceSelector.cs`,
  `src/SystemAudioRecording.Core/Audio/IAudioCapture.cs`,
  `tests/SystemAudioRecording.Audio.MacOS.Tests/MicrophoneDeviceSelectorTests.cs`.
- A4 (`1fcca50`): hardened native tap callback buffer sizing; ASan native test and CI step.
  Files: `native/macos/SarMacAudio.m`, `native/macos/tests/SarMacAudioTest.m`,
  `native/macos/run-native-asan-test.sh`, `.github/workflows/ci.yml`.

## Still open

- A5: restartable finalization and repair.
- A6: hidden environment-variable switches.
- `docs/MACOS_MANUAL_TEST.md` updates for the new behavior.
- Full verification: real-hardware Mac test run and CI run on both macOS and Linux runners.

## Unsure about

- Native tap/mic paths and the ASan helper test can only run on macOS; Linux runs here cover managed code only.
- Some `Integration.Tests` cases skip on Linux (real Pulse/audio capture) and need a Linux runner with audio.
- Restart/recovery behavior under real device hot-plug is covered by unit tests only, not real hardware.
