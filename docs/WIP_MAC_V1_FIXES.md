# Mac v1 fixes — work in progress

Branch: `mini-code/mac-v1-fixes` (from `origin/main`). Tests have not been run on this state.

## Root causes

### A1. Recording does not start when nothing is playing, then stops with an error
- `TapRecoveryPolicy` (`src/SystemAudioRecording.Audio.MacOS/TapRecoveryPolicy.cs`): `ObserveBlock`/`Evaluate` recreated the tap after `stallSeconds` (5 s) without blocks or `zeroAfterDeviceChangeSeconds` of zero buffers, so normal silence was treated as a broken tap and triggered a recreate + "could not be recovered" stop. It also latched on any observed change instead of only real device changes.
  - Change (done): recreate only after `ObserveDefaultOutput` reports a real UID change; silence/zero buffers never trigger `Recreate`. `CoreAudioTapSource` no longer calls `ObserveBlock`.
- `RecordingEngine` (`src/SystemAudioRecording.Core/Recording/RecordingEngine.cs`): tracks were only written when a source delivered blocks, so an idle source (macOS tap sends nothing while nothing plays) never started the timeline and the file length did not follow the clock.
  - Change (done): `PadTracksAlongClock` / `AlignSegmentEnds` fill idle tracks with silence along the shared clock anchor (`SegmentAnchorTicks`); `TimelineAligner.AdvanceTo` keeps the aligner in step with silence written directly to the writer.
- Still to do: fake-source tests for (a) no callbacks for seconds, (b) all-zero buffers, (c) real audio arriving later.

### A2. System/app track is written later than the microphone track (R6)
- `RecordingEngine.StartSession` set `NeedRebase = true` for every track, so each track was anchored at its *own first block timestamp* (`ProcessAvailable` rebases on first block). The macOS tap delivers its first buffer ~300 ms (whole system) / ~90 ms (single app) after capture; the microphone delivers in ~10 ms, so the system track was anchored later than the microphone by the tap's delivery latency.
  - Change (done): one shared anchor for all tracks at Start (`SegmentAnchorTicks`, `Aligner.Rebase(track.Writer.FrameCount, anchorTicks)`, `NeedRebase = false`); arrival lag is measured per track (`SegmentArrivalLagFrames`) and the clock padding stays that far behind the clock so late blocks with earlier capture timestamps still land at the right position.
- Still to verify on the real Mac: offset < 50 ms with microphone not earlier than system; add fake sources with different capture latencies.

### A3. Menu-bar recording indicator does not appear on macOS (R12)
- `AvaloniaTrayIndicator` (`src/SystemAudioRecording.App/Services/ITrayIndicator.cs`): `TrayAvailableOnThisDesktop()` returns true on macOS, so `IsAvailable` is only false when `ShowRecording` has thrown and set `_showFailed = true`; after that `MainWindowViewModel.UpdateTrayIndicator` (`src/SystemAudioRecording.App/ViewModels/MainWindowViewModel.cs`, around line 1930) shows the "no tray area" message on every tick and never retries. Exact throw site on macOS (TrayIcon creation: `Clicked` subscription / `SetIcons` / `Menu` / `IsVisible` order) is not yet confirmed.
  - To change: make the availability check platform-correct for macOS (no Linux-only DBus probe path affecting it, no permanent `_showFailed` latch after a transient failure), create the `TrayIcon` once with `Menu` set before making it visible, avoid macOS-unsupported `Clicked` handling (menu only), and keep the status item visible while recording and when the window is closed.

## Files already edited
- `src/SystemAudioRecording.Audio.MacOS/TapRecoveryPolicy.cs`
- `src/SystemAudioRecording.Audio.MacOS/CoreAudioTapSource.cs`
- `src/SystemAudioRecording.Core/Recording/RecordingEngine.cs`
- `src/SystemAudioRecording.Core/Recording/RecordingContracts.cs` (adds `SourceKind` to `RecordingMessage`, for A4)
- `src/SystemAudioRecording.Core/Audio/StreamingResampler.cs` (`TimelineAligner.AdvanceTo`)
- `tests/SystemAudioRecording.Audio.MacOS.Tests/TapRecoveryPolicyTests.cs`

## Left to do
- A3 tray/menu-bar fix (no app files edited yet).
- A4 silence warnings: per-source warning message and microphone wording (engine/contract part is started; UI side not done).
- Fake-source tests for A1/A2, full test run, Parts B1–B11, `docs/MACOS_MANUAL_TEST.md`.
