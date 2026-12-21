# Mac v1 fixes — work in progress

Branch: `wip/mac-v1-fixes` (PR #14, from `origin/main`).

## Done in this state

- A1 (recording does not start when nothing is playing, then stops with an error):
  - Shared recording-clock anchor in `RecordingEngine.StartSources`; blocks are placed by capture timestamp relative to that anchor.
  - Idle tracks (no blocks yet) are filled with silence along the clock in `PadTracksAlongClock`; once a track has delivered a block it is no longer padded, so delayed blocks are not swallowed.
  - `TapRecoveryPolicy` no longer recreates/gives up on silence or all-zero buffers; only real output-device changes trigger recreation. `TapRecoveryPolicyTests` updated accordingly (old tests asserted the remove-on-zeros behaviour the spec now forbids).
  - New fake-source tests in `tests/SystemAudioRecording.Core.Tests/RecordingEngineTests.cs`:
    - `MacA1_SourceWithNoCallbacksForSeveralSeconds_ThenRealAudio_KeepsFullLengthAndPlacesAudioAtCaptureTime` (fails on main, passes here)
    - `MacA1_AllZeroBuffers_AreRecordedAsSilenceWithoutStoppingOrWarningOfLostAudio` (guards the engine path; the tap-policy side is pinned by `TapRecoveryPolicyTests`)
  - `FakeBackendOptions` gained `InitialDelayMilliseconds`, `System/Application/MicrophonePrebufferMilliseconds`, `PulseIntervalMilliseconds`, `PulseMilliseconds`.
- A2 (system track written later than microphone):
  - All tracks share one anchor; a pre-roll (negative capture timestamp) is trimmed, so tap prebuffer and microphone line up.
  - New test `MacA2_TapAndMicrophoneWithDifferentCaptureLatencies_AlignWithin50MsWithMicrophoneNotEarlier` (300 ms tap prebuffer vs 10 ms mic): fails on main (mic ~290 ms early, same as the real Mac), passes here.
  - `AlignSegmentEnds` now keeps the full segment length for tracks that never delivered a block, and ends streaming tracks at last block arrival instead of adding trailing lag silence.
- A3 (macOS menu-bar indicator):
  - `AvaloniaTrayIndicator` creates the `TrayIcon` with its `NativeMenu` already set before attach/visible, does not subscribe `Clicked` on macOS (menu only), retries after a failed show instead of latching `_showFailed`, and updates the status item header (`UpdateRecording`) as well as the tooltip.
  - `MainWindowViewModel.UpdateTrayIndicator` clears `TrayUnavailableMessage` once showing succeeds.
  - New App test `Tray_TransientShowFailure_IsRetriedOnNextUpdateAndMessageClears`.

## Still open (this branch is not ready to merge)

Three Linux integration tests fail intermittently with the new silence padding: the measured 440 Hz amplitude in a late segment is ~0.23 instead of the expected range 0.25-0.55 (on main the same tests pass 3/3):

- `SystemAudioRecording.Integration.Tests.LinuxSingleAppCaptureTests.DirectMonitor_IncludesStreamsOpenedAfterRecordingStarts`
- `SystemAudioRecording.Integration.Tests.LinuxSingleAppCaptureTests.DirectMonitor_ContinuesWithSilenceWhenAppStops_AndEndsOnlyWhenAppExits`
- `SystemAudioRecording.Integration.Tests.LinuxBackendPipelineTests.ApplicationRecording_WithoutMonitorStreamSupport_MovesStreamToPrivateSinkAndCleansUp`

Findings so far:
- The Linux fake-player blocks carry timestamps equal to wall-clock time (`arrival lag ~0`), so they do not need clock padding at all; padding only matters for tracks that have never delivered a block (A1).
- During a traced passing run, `PadTracksAlongClock` never wrote padding (the `HasReceivedBlock` guard skipped the track), and `AlignSegmentEnds` used `min(segmentFrames, written + lastLag)`.
- A real mismatch was found: `SegmentAnchorTicks` is captured at the start of `StartSources`, which runs before `session.Clock.Start()` in `RunWorkerAsync`; the clock zero therefore lags the anchor by the source-start time (traced ~145 ms). Block timestamps then run ahead of `Clock.Elapsed`, which makes `AlignSegmentEnds` cut the tail and makes `Plan` trim whole blocks (`trim=20` / `trim=19.7` seen in the trace). Starting the clock before `StartSources` (also on resume) is the next thing to change.
- Not yet identified: why the late-window 440 Hz amplitude drops to ~0.23 in the failing runs; a trace of a failing run (pad/align/trim lines) was not captured before stopping. Likely candidates are trailing silence from the `AlignSegmentEnds` end-frame estimate or silence inserted by the trim of whole blocks near the end.

## Remaining after that

- A4 and Part B (separate chat): silence-warning UX, duplicated error messages, and the rest of `mac-v1-fix-prompt.md`. The microphone silence-warning button text change from the earlier WIP is still present in `RecordingEngine.IssueSilenceWarning` and belongs to A4.
- Run the full suite (App, Core, Audio.MacOS, Integration) after the integration fixes.

Next chat: after fixing the integration tests, run the four timing tests fixed in PR #10 20 times each to check the new engine did not bring back flakiness.
