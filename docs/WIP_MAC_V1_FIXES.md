# WIP: Mac v1 fixes (A1 engine change), integration tests still failing

Branch: `mac-v1-fixes-a1-a3`, based on PR #16 head `6861262` (A1-A3). Not pushed.

## Done

- **A1 engine change (clock and anchor at Start)** in `src/SystemAudioRecording.Core/Recording/RecordingEngine.cs`:
  - `StartSources` now takes the segment anchor and calls `session.Clock.Start()` before any source's `Start` is called.
  - Each source is started on its own long-running thread, so a blocking `Start` (macOS tap `AudioDeviceStart` waiting for audio) delays only that source.
  - `StopSources` / `DisposeSource` never block on a source whose `Start` has not returned yet: the start thread stops and disposes it as soon as `Start` returns.
  - Per-source capture timestamps are placed relative to the anchor, so a source's startup latency becomes leading silence on that track only.
- **Failing test for the real Mac behaviour** (`tests/SystemAudioRecording.Core.Tests/RecordingEngineTests.cs`):
  - `MacA1_SystemSourceSilentForTenSecondsWhileMicrophoneDeliversFromStart_ClockAndBothTracksCoverTheWholeRecording` — modelled on the real Mac: the fake system source's `Start` blocks for 10 s (then audio flows), the microphone delivers from Start. Expected: elapsed runs from Start, both files ~20 s, first ~10 s of the system track silent, microphone's first 10 s present, pulses aligned within 50 ms. Fails on the old engine (clock stuck at 00:00), passes now.
  - `MacA1_StopWhileSystemSourceStartIsStillBlocked_StopsPromptlyAndStopsTheSourceOnceStartReturns` — Stop completes in under 2.5 s while the system `Start` is blocked; the source is stopped and disposed when `Start` returns.
  - `FakeAudioCaptureBackend` gained `SystemStartBlocksMilliseconds`, `MicrophoneStartBlocksMilliseconds`, per-source initial delays, `StopCount` and `DisposeCount`.
- **Linux direct-monitor timeline** (`src/SystemAudioRecording.Audio.Linux/PulseMonitorStreamSource.cs`), needed because the engine anchor moved before `Start`:
  - Timeline origin is the start of `Start` (shared with the engine anchor), while playout warm-up and the warm-up deadline still start after discovery (`pacingStartTicks`).
  - Fixed a backward timestamp jump on the first write (the no-history fallback now uses the stream's timeline origin, not `playoutAnchor - prebuffer`).
- Last full run: `Core.Tests` 45, `App.Tests` 39, `MacOS.Tests` 25 passed; one full run also passed `Integration.Tests` (29 passed, 6 skipped), a later one did not.

## Still failing (intermittent, timing dependent)

Run together in one process, the three integration tests
`DirectMonitor_IncludesStreamsOpenedAfterRecordingStarts`,
`DirectMonitor_ContinuesWithSilenceWhenAppStops_AndEndsOnlyWhenAppExits`,
`ApplicationRecording_WithoutMonitorStreamSupport_MovesStreamToPrivateSinkAndCleansUp`
failed in about 9 of 20 batches; `ApplicationRecording_WithoutMonitorStreamSupport...` never failed. They pass alone; they fail under parallel test-class load. The same failure occurs on the baseline commit (1 of 10 batches), so it is a pre-existing flake, but it happens more often after this change.

The failing assertion is an amplitude window over the tone, for example `Segment(samples, 2.6, 3.3)` at 1000 Hz = 0.034 (limit 0.25). In one failing file the 440 Hz window also read 0.25-0.55 at first and 0.034 later, so both the 440 Hz and 1000 Hz windows were affected.

Phase discontinuity found in a saved failing WAV (`/tmp/fail.wav`, not committed):
- Short 0.1 s bins across 2.6-3.5 s read ~0.34 at 1000 Hz, but the full 0.7 s window reads 0.034 — the long-window Goertzel cancels while every short bin is at full amplitude.
- Measured tone frequency in the failing file: first stream exactly 440.000 Hz, second (late, live) stream 995.4 Hz instead of 1000 Hz — a 0.5% pitch drop, exactly the `DriftCorrector` clamp (`rawSkew = 1.005`, correction `1 / 0.995`).
- So the samples are not missing in the window; they are resampled with a bogus drift estimate latched when `rawSkew` landed inside the 2% gate (`DriftCorrector.Update`, `src/SystemAudioRecording.Core/Audio/StreamingResampler.cs`), which detunes the tone and cancels the long-window result.

Where samples are inserted or removed / the estimate is biased:
- `DriftCorrector.Update` compares the source's `framePosition` (`FirstFrame`) against chunk timestamps. For the direct-monitor source the initial stream's timestamps follow the chunk index (the fake parec writes a 20-chunk burst at start and the jitter buffer drops the oldest chunks), while `framePosition` advances 960 frames per written chunk; late streams use synthesized `lastCaptureTicks + chunkTicks`. Any chunk drop or timing slip between the two makes `rawSkew` non-1, and the first estimate is latched at full strength after 1 s and clamped to [0.995, 1.005].
- `TimelineAligner.Plan` inserts silence or trims frames when a block's timestamp differs from its expected position; a slight placement error plus the resampler can shift the tone phase mid-stream. Not yet confirmed which of the two (drift resample vs aligner insert/trim) is the primary trigger under load; the measured 995.4 Hz points at the drift clamp.

## Left to do

4. Run 20x each of the three Linux integration tests above, `SeparateRecording_WritesAlignedTracksWithIndependentTones_AndPauseExcludesTime`, `StartupDelay_FirstTimestampAnchorsToFirstAudioArrival`, `BurstyDelivery_TimestampsFollowCaptureTime_AndOnlyOverMaxBurstsDrop`; report failure counts. `BurstyDelivery` failed earlier (2/20, playout delay 321-330 ms vs 300 ms limit) — cause not yet investigated, limit not relaxed. `SlightlyFastClock_TimestampsStillTrackWallClock` also failed once in a full run (timing tolerance).
5. Crash-repair prompt while a recording is in progress after "Show window" (check must run once at startup and never offer the in-progress recording). Failing test + fix not started.
6. Quit (menu bar / Cmd+Q / window close) during a recording: confirm "Stop and save" / "Cancel", finish like Stop (files moved to save folder, MP3/Opus conversion), no shutdown path may delete staging files. Failing tests + fix not started.
- Queued follow-ups from the owner: confirm whether the real macOS tap `Start()` (`AudioDeviceStart` in `native/macos/SarMacAudio.m`) blocks while nothing plays, and whether the test's early windows (0.15 s / 2.6 s) should account for source startup latency.
- A4 and Part B are a separate chat.
