# macOS manual test checklist

These steps check the macOS capture backend by hand on both an **Apple Silicon** Mac and an
**Intel** Mac. They do not need Xcode: download the builds from GitHub Actions.

## 0. Download the builds

1. The `.app` artifacts come from a CI run on `main`, or from **Actions → CI → "Run workflow"** with the branch selected. A pull request run has no `.app` artifacts (packaging and Apple Silicon jobs are skipped there). Open that green **CI** run.
2. Scroll to **Artifacts** and download:
   - `SystemAudioRecorder-macos-app-osx-arm64.zip` on an Apple Silicon Mac, or `SystemAudioRecorder-macos-app-osx-x64.zip` on an Intel Mac (the main app);
   - `SystemAudioRecorder-macos-diagnostic-osx-arm64.zip` or `SystemAudioRecorder-macos-diagnostic-osx-x64.zip` (the command-line diagnostic tool);
   - optionally `SystemAudioRecorder-macos-diagnostic-list-<rid>.zip`, the text listing printed when CI launched the diagnostic on that architecture.
3. Unzip both files into your `Downloads` folder. You get `System Audio Recorder.app` and `System Audio Recorder Diagnostic.app`.
4. Browsers and other download tools mark files as quarantined. The bundles are ad-hoc signed (development signing, not a notarized Developer ID), so macOS will not open them by double-click yet. Do one of:
   - right-click the `.app` and choose **Open**, then confirm **Open** in the dialog; or
   - run `xattr -dr com.apple.quarantine "$HOME/Downloads/System Audio Recorder.app"` and the same for the diagnostic app.

Expected: both apps launch. If macOS says the app is damaged, re-download the zip and use `ditto -x -k <zip> <folder>` or Finder to unzip it (some third-party unzippers drop code-signature metadata).

## 1. Permission prompt (repeat on Apple Silicon and Intel)

1. Double-click `System Audio Recorder Diagnostic.app` in Finder (it opens a Terminal window and runs the test).
   - The first run asks for **System Audio Recording** permission only when capture starts; the permission prompt may appear as "…wants to record this computer's audio" or under System Settings > Privacy & Security > Screen & System Audio Recording.
2. When macOS asks, click **Allow**.
3. Open **System Settings > Privacy & Security > Screen & System Audio Recording** and confirm *System Audio Recorder Diagnostic* is listed and switched on.
4. Also open **Privacy & Security > Microphone** and confirm *System Audio Recorder Diagnostic* is listed (it appears after the microphone prompt, which the diagnostic triggers when it opens the microphone).

Expected: no crash when the permission is denied or not yet granted. If the permission is skipped, the diagnostic still lists apps and devices and reports silent captures with a warning instead of crashing.

## 2. Diagnostic listing and capture (repeat on Apple Silicon and Intel)

1. In Terminal run:
   ```bash
   "/Applications/System Audio Recorder Diagnostic.app/Contents/MacOS/SystemAudioRecording.MacOS.Diagnostic" --list
   ```
   (adjust the path if you unzipped elsewhere).
   - Expected: `Native helper: loaded from ...`, `Backend availability: supported`, `System audio capture (tap) API: present`, a list of apps currently playing audio (empty list if nothing is playing), and a list of input devices.
2. Play some music or a video in one app (for example Music, Safari or Chrome) and speak into the microphone, then run:
   ```bash
   "/Applications/System Audio Recorder Diagnostic.app/Contents/MacOS/SystemAudioRecording.MacOS.Diagnostic" --seconds 5 --output ~/Desktop/sar-diagnostic
   ```
3. Expected output:
   - `Apps playing audio`: the playing app is listed (for Chrome/Safari, look for the browser name, not only a "Helper" process).
   - `== system audio ==` → `result: ... frames (5.00s), peak -XX.X dBFS, non-silent NN.N%` and `~/Desktop/sar-diagnostic/system-audio.wav`.
   - `== app '<name>' (...) ==` → `app-<name>.wav` with non-silent audio.
   - `== microphone '...' ==` → `microphone-....wav` with non-silent audio when you spoke.
   - No terminal faults; silent captures print a WARNING instead of "OK".
4. Open the WAV files (QuickTime Player or `afplay`). Expected: the system WAV contains what was playing, the app WAV contains only that app, the microphone WAV contains your voice.

## 3. Main app: whole system (repeat on Apple Silicon and Intel)

1. Open `System Audio Recorder.app` (right-click → Open on first launch). Allow the audio recording permission when asked; check System Settings > Privacy & Security > Screen & System Audio Recording lists *System Audio Recorder* and it is switched on.
2. Choose **whole system** as the source, start recording, play a video or music for ~15 seconds, then stop.
3. Expected: elapsed time and the level meter move while audio plays; the recorder saves the output in the chosen folder; playing the file reproduces the audio. No other app is muted while recording.

## 4. Main app: single app (repeat on Apple Silicon and Intel)

1. Start playback in one app (for example Music or a browser tab). Refresh the source list in the app.
2. Expected: the playing app is listed once with its own name, even when the audio comes from helper processes (Chrome/Safari).
3. Select the app, record for ~15 seconds while it plays, and also start a sound in a second app.
4. Expected: the saved file contains the selected app's audio and not the second app's audio.
5. Stop playback in that app, refresh and try to capture it: expected — a clear "not playing audio right now" message, not a crash.

## 5. Main app: microphone

Note: on a MacBook used with an external display and the lid closed (clamshell mode), the built-in microphone is turned off and records only digital silence. Open the lid or choose another microphone for microphone tests.

1. Choose the microphone source (optionally pick an input device), start recording, speak, stop.
2. Expected: level meter moves with your voice; saved file contains your voice.

## 6. Device change during recording

1. Start a whole-system recording while audio is playing through the built-in speakers.
2. While recording, connect Bluetooth headphones or change the output device in **System Settings > Sound** (repeat with a change from headphones back to speakers).
3. Expected: playback keeps working; within about a second the recording continues on the new output device (the app shows a notice that the tap was recreated). The saved file contains audio from both before and after the switch, and is not silent afterwards.
4. If audio cannot be recovered the app stops the recording with a clear error and never crashes.

## 7. Permission denied and silence paths

1. Turn off *System Audio Recording* for the app in **System Settings > Privacy & Security > Screen & System Audio Recording**, then start a whole-system recording.
2. Expected: recording either refuses to start with a message pointing at System Settings, or starts but shows a warning notice after a few seconds of silence naming the likely causes (nothing playing, permission denied, DRM-protected content) and the System Settings page. It must not crash. The 10-second silent-source warning still appears.
3. Re-enable the permission and confirm recording works again.

## 8. macOS versions

1. If you have a Mac on macOS 13 or 14.0–14.1 (no process tap API), launch the app.
2. Expected: the app opens, reports that system audio capture needs macOS 14.2 or later, and does not crash or show an empty device list.

## 9. Main window (UI milestone 1)

1. Launch the app for the first time with no settings file (delete `~/Library/Application Support/SystemAudioRecording/settings.json` if present). Expected: a "Before you record" consent notice covers the window and **Start** is disabled; after pressing **I understand — continue** the notice closes and a short consent reminder sits beside the Start button. Relaunch and the notice does not appear again.
2. Check the **Audio source** section. Expected: **System audio (loopback)** is selected, with **Capture** choices Whole system / One app / None (microphone only), a **Record microphone** checkbox and a microphone device list. The **OUTPUT** section shows Separate tracks / One mixed track / Separate tracks and a mix, a format list (WAV, MP3, Opus) and, for MP3 or Opus, a bitrate list. The header shows the save folder and the OUTPUT card shows a one-line summary (source · tracks · format).
3. Switch the capture mode to **Microphone (acoustic)**. Expected: an explanation appears; the system/app source choices are hidden and cannot be selected; the microphone checkbox is checked and locked; the Tracks list offers only **Mixed track (microphone only)**. Switch back to System audio: the previous source and track choices are restored. Quit and relaunch: the chosen mode is remembered.
4. Choose **One app**. Expected: the app list is disabled with a "Looking for apps…" message and then shows either the playing apps or "No apps are playing audio right now. Start playback in an app, then refresh." Press **Refresh** while playback starts and stops in an app; the list updates without a crash. While listing, items show a busy state, and the list becomes empty with a message when nothing plays.
5. Leave **One app** selected with no app chosen and press **Start**. Expected: a clear error names the missing app; nothing starts and the app stays ready. Choose **None (microphone only)**, untick the microphone and press **Start**: expected — a clear prompt to choose a source or turn on the microphone.
6. With Truth/Sound output set to the built-in **speakers** and **Record microphone** ticked in system audio mode, press **Refresh output device** (or restart). Expected: a warning explains that the microphone will pick up the speakers and recommends headphones. Plug in headphones and refresh: the warning disappears and the label reads "Output: Headphones (…)". The warning never appears in Microphone (acoustic) mode.
7. Start a system + microphone recording in **Separate tracks** mode with WAV. Expected: the window title shows "● Recording", a red indicator pill and the elapsed clock appear in the header, level bars move, and all source/output controls are disabled. **Pause** changes the indicator to "Paused" and disables cutting/format changes; **Resume** continues; **Stop** ends the recording, shows "Saved N file(s) to <folder>" with the file names, and **Open folder** opens that folder in Finder.
8. During a system recording, stop playback for about 10 seconds. Expected: a warning says no audio has been detected, lists the likely causes, and offers **Stop and switch to microphone mode**. The app never switches by itself; pressing the button stops the recording and switches the mode for the next recording. If loopback fails at Start (for example permission denied), the error banner shows **Open System Settings › Screen & System Audio**, offers **Switch to microphone mode**, and switching clears the error and notes that the mode changed.
9. On a MacBook with the lid closed (built-in microphone disabled), record in **Microphone (acoustic)** mode with only the built-in microphone selected. Expected: after about 2 seconds a warning says the microphone is sending only zeros and explains the clamshell cause; open the lid or pick an external microphone and the warning clears while recording continues.
10. Record to MP3 and Opus. Expected: on Stop the app shows "Converting…" briefly, then the result lists the converted file(s); the WAV is removed only when conversion succeeded, and any conversion failure is listed in the saved card without losing the other files.

## 10. Settings, recordings, converter, tray and crash repair (UI milestone 2)

1. **Settings** (nav: Settings). The page holds only the **SAVE FOLDER** card and the **About System Audio Recorder** card. Change the save folder with **Change folder…** / **Open folder** / **Use Downloads again**. On the Record page pick a format and bitrate, output mode and sources, then quit and relaunch. Expected: every value is remembered and the main window header shows the current save folder and format. While recording, change the format: expected — the running recording keeps its original format and only the next one uses the new value. See the approximate size per hour in the Format list; MP3/Opus shows a bitrate list and the label uses the chosen bitrate.
2. **Save folder missing at Start**. Delete or make read-only the save folder, then press **Start**. Expected: a clear message names the problem and lets you pick another folder; no partial or lost recording.
3. **Recordings** (nav: Recordings). Record two files, return to the list. Expected: newest first, with name, date, duration, size. Use **Play**, **Open folder**, **Rename** (renaming onto an existing name is refused, never overwrites) and **Delete** (asks for confirmation first). Delete a file in Finder behind the app and refresh: the list notices it is gone without crashing.
4. **Converter** (nav: Convert, or select recordings and **Convert selected**, or drag audio files onto the window, or **Add files…**). Choose MP3 or Opus with a bitrate and an output folder. Expected: per-file progress, **Cancel** stops cleanly and leaves no partial file, a failing file is reported while the rest continue, **Delete the original after a successful conversion** is off by default, existing files are never overwritten, and the note about MP3/Opus → WAV not restoring quality is shown. Start a recording and convert several large files at once: expected — the recording does not drop audio.
5. **Tray / menu-bar indicator**. Start a recording. Expected: the menu-bar icon (macOS) or tray icon (Windows/Linux) shows recording with **Stop recording**, **Show window** and **Quit**. Close or minimise the main window while recording: expected — the indicator stays visible and the window can be reopened from **Show window**; it must not be possible to hide the indicator while recording. If the Linux desktop has no tray, the window stays open with a message saying tray is unavailable.
6. **Crash repair**. Force-quit the app during a recording (Activity Monitor > Force Quit), then relaunch. Expected: a banner reports the unfinished recording that was repaired and where the file was saved; **Dismiss** closes it. If the chosen format was MP3 or Opus, a second banner offers **Convert now** / **Not now**.
7. **Resilience messages**. During a recording, change the output device: expected — a persistent notice says the tap was recreated and the file is kept. Quit the recorded app mid-recording: expected — a persistent notice says the app exited and the file was kept. With a nearly full disk (or a small test volume), expected — an early warning "Disk space is low" appears while recording continues, then the recording stops cleanly and a persistent message says it was stopped before the disk filled and the file was kept. **Dismiss** closes each notice.

## 11. Mac v1 fixes (A4, C1, C2, B3–B11)

1. **Silence warnings (A4)**. Record system + microphone with only the microphone picking up sound (or only the system playing) for about 10 seconds. Expected: the silent source gets its own warning line in the yellow banner; a silent microphone warns about the microphone and offers no "switch to microphone mode" button; the switch offer appears only for a silent or failed system/app source. Warnings clear as soon as that source sends audio.
2. **Level meter (C1)**. Play a metronome or slow percussive track and record the system. Expected: the system level bar jumps on every click and decays over about a second; it never reads "Silent" while clicks are arriving. Stop the recording: both level bars reset to zero and the track cards disappear.
3. **Microphone start (C2)**. Play a track with a clear sound at 0.2–0.5 s and record system + microphone. Expected: the microphone track contains that first sound at the same position as the system track (no ~1 s delay).
4. **Output summary (B3)**. On the record page choose One app and switch between two playing apps, then change format/bitrate and switch to Settings and back. Expected: the one-line OUTPUT summary updates immediately every time.
5. **App list refresh (B4)**. With One app selected, start and stop audio in an app without pressing Refresh. Expected: the app list updates by itself within a few seconds; a chosen app that stops playing stays listed as "Not playing audio right now". Start a recording and change apps: expected — the list does not change while recording.
6. **Microphone mode track (B5)**. Switch Speaker capture mode to Microphone (acoustic). Expected: the Tracks dropdown already shows "Mixed track (microphone only)" without picking it, and a note says this mode does not work with headphones and also records room noise.
7. **Duplicate messages (B6)**. Trigger a stop with a single message (for example quit the recorded app, or a failed recovery). Expected: the sentence appears once, in one banner only, never repeated in both the red and yellow banners.
8. **Controls stay visible (B8)**. Produce several warnings and errors (silence warning + terminal fault + result). Expected: Start/Pause/Resume/Stop/Discard remain visible at the bottom of the window while banners show.
9. **Record page options (B9)**. On the Record page, each format in the Format list shows an approximate size per hour and the label uses the selected bitrate. The Record page offers speaker capture mode, the source/app choice, record microphone and the microphone device; these are remembered after relaunch.
10. **Save folder display (B10)**. Pick a folder path with a trailing slash. Expected: the header and Settings show it without a trailing slash doubling.
11. **Discard (B11)**. Start a recording, press **Discard**. Expected: a confirmation says it cannot be undone; Cancel returns to recording with files intact; confirming stops the recording, deletes its files, and the Recordings list does not show them. No file is deleted without the confirmation.
12. **Recordings list (B1, B2)**. Put an unrelated MP3/WAV (for example a download) in the save folder. Expected: it is not listed and cannot be deleted from the app. Check two rows and press **Delete**: expected — the confirmation names "2 recordings (…)" and both files, only those two are deleted, and Play/Rename are disabled while several are checked.

## 12. Mac retest fixes (A1–A5) and hidden switches

### Hidden switches (environment variables only)

These switches exist for the owner's test build. They have no UI and are off by default. Set them
when launching the app from Terminal; `open --env` passes the variable to the app process:

```bash
open --env SAR_TAP_AUTOSTART=1 "/Applications/System Audio Recorder.app"
open --env SAR_RENDER=software "/Applications/System Audio Recorder.app"
open --env SAR_DIAG_LOG=/tmp/sar-diag.log "/Applications/System Audio Recorder.app"
```

| Variable | Values | Effect |
| --- | --- | --- |
| `SAR_TAP_AUTOSTART` | `1` (default off) | Old tap autostart behaviour (`kAudioAggregateDeviceTapAutoStartKey = YES`), to compare A1 with one build. Off uses `NO`. |
| `SAR_RENDER` | `metal`, `opengl`, `software` | Avalonia rendering mode on macOS. Use `opengl` or `software` to investigate the crash in `libSkiaSharp` on the Metal render thread. Unset or unknown keeps the default (`metal`). |
| `SAR_DIAG_LOG` | file path | Writes timestamped lines for each start call (enter/return), the first callback per source, device changes and every tap recreate attempt with its error/OSStatus. No audio content is written, and nothing is logged from an audio callback. |

`SAR_DIAG_LOG` writes to the file in the given path (for example `/tmp/sar-diag.log`); open it in
Console or TextEdit after reproducing a problem.

### Owner checks

1. **A1 — AirPods with nothing playing.** Connect AirPods, play nothing, record system + microphone
   for about 10 seconds and speak. Expected: the microphone track contains your voice from the
   start (no wait until playback begins) and the system track is silent. Compare with
   `SAR_TAP_AUTOSTART=1`: the old build waits for playback before the microphone starts. Then start
   music: expected — the recording starts capturing system audio.
2. **A2 — AirPods disconnect and reconnect during a recording.** Record whole system to AirPods,
   disconnect the AirPods, wait a few seconds and reconnect them. Expected: the recording does not
   stop, a notice says the tap was recreated, and the recording continues on the new output device.
   macOS pauses playback on reconnect: press Play by hand. Expected — the level meter moves again
   and the saved file contains audio from before and after the switch.
3. **A3 — Microphone fallback.** Record microphone (or system + microphone) with a selected
   microphone such as a USB or Bluetooth microphone. Unplug or disconnect that microphone while
   recording. Expected: the recording does not stop; the app falls back to the default input
   device (built-in microphone), shows a notice, and the saved file contains audio again once it
   connects. The microphone level meter names the microphone in use (the built-in microphone)
   while the selected one is away, and shows the selected microphone's name again when it
   returns. Reconnecting the original microphone does not end the recording.
4. **A4 — Hardened tap callback.** Record system audio while switching output devices and while
   quitting the recorded app. Expected: no crash; recording continues until Stop. The native
   AddressSanitizer test runs in CI on macOS (step in the CI workflow); report any sanitizer
   output from the run log.
5. **A5 — Crash repair.** Record separate system + microphone WAV, mixed WAV and MP3 recordings.
   For each, press **Stop** and force-quit the app during finalization (while it shows
   "Converting…" or immediately after Stop). Relaunch. Expected: a banner names the repaired
   recording and where it was saved; the files under their final names are recovered without
   duplicates or overwrites; an unfinished MP3/Opus conversion is finished; the manifest is
   removed after repair. For an **old unfinished manifest** (force-quit during recording with an
   earlier build, then run the new build): expected — repair recognises `<BaseName>_<SourceKey>.wav`
   for separate tracks, `<BaseName>.wav` for a single track and `<BaseName>_mixed.wav` for a mixed
   track, registers the files, removes the manifest and does not create duplicates. If nothing can
   be recovered, the banner says so once and **Dismiss** stops the prompt at later launches.
6. **A6 — Diagnostic log.** Launch with `SAR_DIAG_LOG=/tmp/sar-diag.log`, record system +
   microphone, switch the output device once, stop, then open `/tmp/sar-diag.log`. Expected:
   ISO-8601 timestamps; `Start enter` / `Start return` for both sources; `first callback` for each
   source; `device change notification` and a tap recreate attempt line with an OSStatus on the
   device switch; no audio samples or content.

## 12b. UI retest checks (Task B)

1. **B1 — Size labels.** The OUTPUT card shows the total size hint under the summary line, and the
   format and bitrate lists say their value is per file. With whole system + microphone, separate
   tracks and WAV (2 files) the hint shows 1382 MB per hour for 2 files; untick the microphone and
   it shows 691 MB per hour for 1 file. It updates at once when tracks, format, bitrate, source or
   the microphone checkbox change. Choose MP3 192 kbps and check the list values still match the
   estimate.
2. **B2 — App list during recording.** Record single app. Start or stop music in another app while
   recording: the app list and "N apps are playing audio." update, the selected app stays selected
   and the saved selection does not change. Stop recording: the list refreshes once more.
3. **B3 — Device lists and output device.** Plug in or unplug an output device while recording:
   the output label, echo warning and headphone check follow the current output device. Plug in or
   unplug a microphone while recording (microphone mode or system + microphone): the list
   refreshes, but the running microphone stays selected and shown. Without a saved microphone
   choice, a newly connected default microphone does not replace the current selection while it is
   still in the list. After Stop, the lists settle on the new defaults. Unplug the selected
   microphone: the notice names the microphone that will be used instead, both while idle and
   after Start, and the saved choice is kept. Plug it back in: the saved microphone returns. While a
   recording runs, the Microphone box and the App box keep showing the chosen device or app —
   never the placeholder — when it leaves the list and when it returns; while idle the Microphone
   box falls back to the default microphone as before.
4. **B4 — Silent microphone hint.** Record microphone mode with the selected microphone being the
   built-in microphone and the lid closed (or input muted): the "No microphone signal for 2 seconds"
   warning appears only after about two seconds. With an external microphone silent, it does not
   appear.
5. **B5 — Fault kinds.** During recording switch the output device or quit the recorded app: the
   persistent banner describes the problem. When the recovery message arrives ("Recording
   continues", "The microphone in use is now …"), the outage banner clears without reading its
   text. A low-disk warning while recording stays a warning banner; a low-disk stop keeps its banner
   after Stop. A real permission error still shows its message and System Settings link.
6. **B6 — Microphone-mode offers.** With speakers selected, a silent system recording offers "Stop
   and switch to microphone" for whole-system and single-app scope, including without a microphone
   track. With speakers selected and the source set to None, a silent microphone (or system audio
   with sound and a silent microphone) does not offer it. With headphones selected it is never
   offered. A Start failure caused by the microphone or with headphones selected does not offer it;
   other Start errors (permission denied, unavailable system audio) still offer it.
7. **B7 — Consent reminder.** Accept consent: exactly one reminder shows under the Start button
   whenever the app is ready to record. Press Start: it is hidden while recording and returns after
   Stop.

## 12c. Menu bar, hidden window and tray menu (PR #29 follow-up)

1. **Application menu name.** Launch the app from the Dock or `open "System Audio Recorder.app"`. The
   menu bar shows "System Audio Recorder" next to the Apple menu, not "Avalonia Application". Open
   that menu: it has "About System Audio Recorder" (no "About Avalonia"), plus the usual Hide and
   Quit items. Press Cmd+Q while idle: the app quits without a question; while recording: the "Stop
   and save" question appears as before.
2. **About item.** Choose "About System Audio Recorder" while idle: a small About window opens
   (see section 12d), not the Settings page. Repeat while recording (also with the window hidden
   behind the tray icon): the About window opens and the recording keeps running.
3. **Window hidden while recording, then Stop and quit.** Start a recording (MP3), close the
   window (it hides; the tray icon stays), choose "Stop and quit" in the tray menu. The tray icon
   stays until the MP3 files exist; the `.wav` intermediate files are gone; the app quits with no
   question and the files are in the save folder.
4. **Hidden recording ends by itself.** Start a recording, close the window, and let the recorded
   app exit or the recording stop itself (or choose "Stop recording" only when it is offered, i.e.
   with the window visible): the window appears again with the result or error message. The app
   never stays running with neither a window nor a tray icon.
5. **Reopen while hidden.** While recording with the window hidden (and also when minimized),
   click the Dock icon or run `open "System Audio Recorder.app"`: the window comes back (a
   minimized window is restored) and the recording continues.
6. **Tray menu follows visibility.** With the window visible (or minimized) the tray menu shows
   "Show window", "Stop recording", "Quit". Close the window: the menu now shows "Show window",
   "Stop and show window", "Stop and quit", with the status line still at the top. Click the
   tray icon again to confirm the new items are really there; reopen the window and confirm the
   original items return.
7. **Stop and show window.** With the window hidden and recording, choose "Stop and show window":
   the files are saved and the window appears with the result.
8. **Failed save or conversion does not quit.** With the window hidden and recording to a folder
   that becomes unwritable or full (or a conversion failure), choose "Stop and quit": the app does
   not quit; the window appears with the error or low-disk message.
9. **Menu item chosen twice.** Choose "Stop and quit" (or "Stop and show window") twice quickly,
   and also after the recording has already stopped: nothing is duplicated and the app does not
   crash.
10. **Close and quit while idle.** With no recording running (also right after a finished
    recording), click the red close button: the window closes and the app exits with no error,
    no dialog and no window coming back. Launch again and press Cmd+Q (or choose Quit): the app
    exits the same way.
11. **"Stop and quit" while nothing is playing.** Start a recording with nothing playing (the
    silence warning "No audio has been detected" appears), close the window and choose "Stop and
    quit" in the tray menu: the files are saved and the app quits; it does not come back to the
    window with the silence warning. Repeat after a live "Recording continues" notice (for
    example reconnect a microphone while recording): "Stop and quit" still saves the files and
    quits. If the recording stops because the disk is full while "Stop and quit" is chosen, the
    app does not quit and the window appears with the low-disk message visible.

## 12d. About window

1. **Open while idle.** Choose "About System Audio Recorder" in the app menu (or the button on the
   Settings page). Expected: a small window 600 wide, as tall as its content, titled "About System
   Audio Recorder" shows the app name, `Version 1.0.0`, `Built <yyyy-MM-dd> · commit <short hash>`,
   `.NET <version> · Avalonia <version>`, `License: MIT`, an **Updates** card with **Check now**
   and **Open release page**, an **ABOUT** card, and a clickable repository link
   `https://github.com/TezaSoe/SystemAudioRecorder`. All of it is visible without scrolling, also
   after a status line appears below the buttons; only on a very small screen the window stops at
   the screen edge and scrolls. Closing it leaves the main window as it was.
2. **While recording.** Start a recording and open About from the app menu. Expected: the About
   window opens and the recording keeps running and unchanged. Opening About again brings the same
   window forward instead of opening a second one.
3. **While the main window is hidden.** Hide the main window while recording and choose About from
   the app menu. Expected: the About window appears without showing the main window, and the
   recording keeps running.
4. **Check now, online.** With internet access, press **Check now**. Expected: the status line shows
   "Checking…" then either "Newer version available: <version>." or "You have the latest version."
   (or "No release has been published yet." when there is no release). The app never downloads or
   installs anything. **Open release page** opens the GitHub releases page in the default browser.
5. **Check now, offline.** Disconnect from the network and press **Check now**. Expected: the status
   line reports that the update check could not reach GitHub, the window stays usable, and the app
   does not crash or hang.
6. **Theme.** Open About in light and dark theme. Expected: the window follows the app's colours and
   every text is readable in both.

## 12e. Tracks list, free disk space, missing save folder and USB drive (PR #30 review)

Use test recordings only for every step that pulls out a drive. After each step, check the saved
setting under Settings is still the folder you chose.

### Tracks, format and bitrate lists (point 7 and point 4)

1. **Microphone mode Tracks list.** On the Record page choose "Microphone (acoustic)". Expected:
   the Tracks box shows "Mixed track (microphone only)" as the selected, visible item — not a blank
   box. Switch back to system audio: your earlier choice ("Separate tracks", "One mixed track" or
   "Separate tracks and a mix") is selected again and Settings still shows that saved choice.
2. **Switch through menu and repeatedly.** Start the app in microphone mode from the start (choose
   it, quit, launch again) and check the Tracks box is filled. Then use "Stop and switch to
   microphone mode" while recording and switch between system audio and microphone several times.
   The Tracks box is filled and selected every time.
3. **Format and bitrate boxes.** On the Record page with microphone mode on, change Format and
   Bitrate through the drop-downs with the mouse, repeating and going back and forth:
   WAV -> Opus -> another bitrate -> MP3 -> another bitrate -> Opus. After every change both boxes
   still show the chosen value (never blank), the size hint matches the format and bitrate shown,
   and the OUTPUT line below (for example "Opus 192 kbps") matches too.

### Free disk space line (point 9)

1. **Line on the Record page.** Under the size estimate in the OUTPUT card there is a line like
   `Free on this disk: 45.2 GB, enough for about 21 hours`. Compare the GB figure with Finder's
   "Get Info" for the save folder's volume (allow for the customary unit difference).
2. **Live updates.** Change the format and bitrate: the time estimate updates at once. Start a
   recording and keep the window visible: the line keeps updating about every 5 seconds. When a
   recording ends, the line updates again. Close the window (hidden): nothing changes on disk; show
   the window again and the line refreshes at once.
3. **Unknown value.** Point the save folder at a drive that disappears (see below): the line is
   hidden, never showing an invented number.
4. **Low space warning.** Fill a small test volume (for example a USB stick) until about 180 MB is
   free. Expected: the line is replaced by a red highlighted box with bold text such as
   `Low disk space: 180 MB free. Recording stops automatically at 20 MB.` It is readable in light
   and dark theme and appears even before Start. While recording, the same low-disk warning does
   not appear a second time in the general warning banner on the Record page (it still appears in
   the banner on other pages and while the window is hidden). Free space and the normal line return
   as soon as there is enough room.
5. **Calculations.** On a WAV, separate-track recording the estimate counts one WAV per track; for
   MP3 and Opus it counts the WAV tracks plus the converted files; for "Separate tracks and a mix"
   it also counts the mixed file. Under one hour the time reads in minutes; over 100 hours it reads
   "more than 100 hours".

### Save folder on a USB drive (points 8 and 10)

1. **Free space on the USB volume (point 8).** Put the save folder on an external USB drive, then
   on the Record page check the free-space line matches the USB drive's free space, not the
   internal disk's (compare with Finder). Choose the internal disk again and confirm the line
   follows the internal disk.
2. **Drive not connected at launch.** Quit the app. Unplug the USB drive (eject it first) and
   launch the app again. Expected on the Record page, in place of the free-space line:
   `The save folder is not available: <path>. Connect the drive or choose another folder.` with a
   **Change folder…** button. Settings still shows the USB folder, no folder was recreated and the
   app did not switch to Downloads. Pressing Start shows the same error as before.
3. **Drive removed while idle, then back.** With the app idle and the window visible, eject the USB
   drive. Within about 5 seconds the same message and button appear. Connect the drive again: the
   message disappears by itself, the free-space line returns, Start works, the Recordings page
   lists the files on the drive, and any unfinished recording on the drive is offered for repair as
   at launch.
4. **Change folder from the message.** With the drive missing, press **Change folder…**, pick a
   folder on the internal disk. The message is replaced by the free-space line and Settings shows
   the new folder.
5. **Drive removed during a recording (test recordings only).** Start a test recording to the USB
   drive and record for at least 10 seconds. Note the time when you unplug the drive. Expected: the
   app does not crash or hang, leaves the recording state, and the red banner says
   `The recording stopped because the save folder is no longer available: <path>. Connect the
   drive again to recover what was saved.` There is no "Switch to microphone mode" button in that
   banner. Connect the drive again with the Record page visible: within about 5 seconds the red
   banner disappears by itself, the free-space line returns and the yellow repair offer appears
   (if no offer appears, restart the app). Accept the repair: expected — a green banner like
   `Recovered 2 files to <path>:` lists the recovered files with an **Open folder** button, the
   state text next to the buttons reads **Ready**, and the yellow notice in the OUTPUT card stays
   as it was. If some repair steps failed, a warning banner stays and names them. The part of the
   recording the file system kept is recovered; if the drive lost the files, the app reports that
   nothing could be repaired. Check the recovered recording against the time you noted: at most
   about 3 seconds are missing at the end. Repeat this test three times.

## 12f. PR #30 Mac check retest (record card, delete dialog, converter notes, recorder meter)

1. **Recording card and scroll (Record page).** With the HIGHEST card in the window, the
   **RECORDING** card is the first card on the Record page and is hidden while idle. Start a
   recording while the page is scrolled all the way down (for example with a warning or low-disk
   box showing): expected — the page jumps to the top at once, the RECORDING card appears there
   with the level meters above its controls. Pause and resume: the page does not jump again.
   Stop: the card disappears and the page stays usable.
2. **Delete recordings from a long list.** With 30 or more recordings on the Recordings page,
   press **Delete** for one recording and then for two checked recordings. Expected: the question
   appears in a centered dialog over the dimmed page ("Delete this recording?" with the name, or
   "Delete these recordings?" with up to five names and "N more"), the Play / Open folder / Rename
   / Delete buttons and the Rename field sit above the list, **Cancel** has focus, Esc cancels,
   Enter only confirms while **Delete** in the dialog has focus. Cancel deletes nothing.
3. **Converter heading and quality note.** Open **Convert** and add one WAV file, one MP3 file and
   one Opus file (WAV only first): the heading reads "Convert recordings to WAV, MP3 or Opus…".
   With only WAV files there is no note under the format line for MP3, Opus or WAV. Add an MP3 or
   Opus file: for MP3 or Opus target the note says "Converting a compressed file again lowers the
   quality a little."; for WAV target it says "Converting MP3 or Opus to WAV does not restore lost
   quality. The file only gets larger." The note appears as soon as one compressed file is in the
   list and disappears when only WAV files remain or those files finish converting; changing the
   target format updates it at once.
4. **Converter summary clears.** Convert one file; the summary line says "1 converted." Add
   another file: the summary disappears. Convert it, then press **Clear finished**: the summary
   disappears with the rows.
5. **Silence warning offer gone when the recording ends.** Record system audio with nothing
   playing until the "No audio has been detected" warning and its **Stop and switch to microphone
   mode** button appear, then press **Stop**. Expected: the offer is gone (it does not stay in
   the next error banner). Start recording and pull out the USB save drive as in 12e step 5: the
   error banner has no switch button. Start a system-audio recording when capture cannot start:
   the offer is still shown there until **Dismiss**.

## 13. What to report

For each step that fails, note: Mac model and macOS version, which artifact (arm64/x64, app or diagnostic), the exact step number, the text of any error or the Terminal output, and whether other audio kept playing. Attach the diagnostic Terminal output if the capture was silent.
