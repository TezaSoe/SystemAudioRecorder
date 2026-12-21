# macOS manual test checklist

These steps check the macOS capture backend by hand on both an **Apple Silicon** Mac and an
**Intel** Mac. They do not need Xcode: download the builds from GitHub Actions.

## 0. Download the builds

1. Open the **Actions** tab of `TezaSoe/SystemAudioRecording` and open the latest green **CI** run for your branch.
2. Scroll to **Artifacts** and download:
   - `SystemAudioRecording-macos-app-osx-arm64.zip` on an Apple Silicon Mac, or `SystemAudioRecording-macos-app-osx-x64.zip` on an Intel Mac (the main app);
   - `SystemAudioRecording-macos-diagnostic-osx-arm64.zip` or `SystemAudioRecording-macos-diagnostic-osx-x64.zip` (the command-line diagnostic tool);
   - optionally `SystemAudioRecording-macos-diagnostic-list-<rid>.zip`, the text listing printed when CI launched the diagnostic on that architecture.
3. Unzip both files into your `Downloads` folder. You get `System Audio Recording.app` and `System Audio Recording Diagnostic.app`.
4. Browsers and other download tools mark files as quarantined. The bundles are ad-hoc signed (development signing, not a notarized Developer ID), so macOS will not open them by double-click yet. Do one of:
   - right-click the `.app` and choose **Open**, then confirm **Open** in the dialog; or
   - run `xattr -dr com.apple.quarantine "$HOME/Downloads/System Audio Recording.app"` and the same for the diagnostic app.

Expected: both apps launch. If macOS says the app is damaged, re-download the zip and use `ditto -x -k <zip> <folder>` or Finder to unzip it (some third-party unzippers drop code-signature metadata).

## 1. Permission prompt (repeat on Apple Silicon and Intel)

1. Double-click `System Audio Recording Diagnostic.app` in Finder (it opens a Terminal window and runs the test).
   - The first run asks for **System Audio Recording** permission only when capture starts; the permission prompt may appear as "…wants to record this computer's audio" or under System Settings > Privacy & Security > Screen & System Audio Recording.
2. When macOS asks, click **Allow**.
3. Open **System Settings > Privacy & Security > Screen & System Audio Recording** and confirm *System Audio Recording Diagnostic* is listed and switched on.
4. Also open **Privacy & Security > Microphone** and confirm *System Audio Recording Diagnostic* is listed (it appears after the microphone prompt, which the diagnostic triggers when it opens the microphone).

Expected: no crash when the permission is denied or not yet granted. If the permission is skipped, the diagnostic still lists apps and devices and reports silent captures with a warning instead of crashing.

## 2. Diagnostic listing and capture (repeat on Apple Silicon and Intel)

1. In Terminal run:
   ```bash
   "/Applications/System Audio Recording Diagnostic.app/Contents/MacOS/SystemAudioRecording.MacOS.Diagnostic" --list
   ```
   (adjust the path if you unzipped elsewhere).
   - Expected: `Native helper: loaded from ...`, `Backend availability: supported`, `System audio capture (tap) API: present`, a list of apps currently playing audio (empty list if nothing is playing), and a list of input devices.
2. Play some music or a video in one app (for example Music, Safari or Chrome) and speak into the microphone, then run:
   ```bash
   "/Applications/System Audio Recording Diagnostic.app/Contents/MacOS/SystemAudioRecording.MacOS.Diagnostic" --seconds 5 --output ~/Desktop/sar-diagnostic
   ```
3. Expected output:
   - `Apps playing audio`: the playing app is listed (for Chrome/Safari, look for the browser name, not only a "Helper" process).
   - `== system audio ==` → `result: ... frames (5.00s), peak -XX.X dBFS, non-silent NN.N%` and `~/Desktop/sar-diagnostic/system-audio.wav`.
   - `== app '<name>' (...) ==` → `app-<name>.wav` with non-silent audio.
   - `== microphone '...' ==` → `microphone-....wav` with non-silent audio when you spoke.
   - No terminal faults; silent captures print a WARNING instead of "OK".
4. Open the WAV files (QuickTime Player or `afplay`). Expected: the system WAV contains what was playing, the app WAV contains only that app, the microphone WAV contains your voice.

## 3. Main app: whole system (repeat on Apple Silicon and Intel)

1. Open `System Audio Recording.app` (right-click → Open on first launch). Allow the audio recording permission when asked; check System Settings > Privacy & Security > Screen & System Audio Recording lists *System Audio Recording* and *SystemAudioRecording* is on.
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

## 10. What to report

For each step that fails, note: Mac model and macOS version, which artifact (arm64/x64, app or diagnostic), the exact step number, the text of any error or the Terminal output, and whether other audio kept playing. Attach the diagnostic Terminal output if the capture was silent.
