using System.Diagnostics;
using System.IO;
using SystemAudioRecorder.App.Services;
using SystemAudioRecorder.App.ViewModels;
using TezaSoe.SystemAudioRecording.Core.Audio;
using TezaSoe.SystemAudioRecording.Core.Conversion;
using TezaSoe.SystemAudioRecording.Core.Models;
using TezaSoe.SystemAudioRecording.Core.Recording;
using TezaSoe.SystemAudioRecording.Core.Settings;
using Xunit;

namespace SystemAudioRecorder.App.Tests;

public class MainWindowViewModelTests
{
    private static AppSettings BaseSettings() => new()
    {
        ConsentAcknowledged = true,
        Format = RecordingFormat.Wav,
        OutputMode = OutputMode.Separate,
        MicrophoneEnabled = true,
        SpeakerCaptureMode = SpeakerCaptureMode.SystemAudio,
    };

    private static async Task StartAndWaitForRecordingAsync(VmHarness h)
    {
        await h.ViewModel.StartCommand.ExecuteAsync(null);
        await Wait.UntilAsync(() => h.ViewModel.State == RecordingState.Recording, what: "recording to start");
    }

    private static async Task StopAndWaitAsync(VmHarness h)
    {
        await h.ViewModel.StopCommand.ExecuteAsync(null);
        await Wait.UntilAsync(() => h.ViewModel.State is RecordingState.Completed or RecordingState.Faulted or RecordingState.Idle, what: "recording to stop");
    }

    // Consent (R14)

    [Fact]
    public async Task FirstRun_ShowsConsent_AndStartIsDisabledUntilAccepted()
    {
        var settings = new InMemorySettingsService(new AppSettings());
        await using var h = new VmHarness(settings: settings);

        Assert.True(h.ViewModel.IsConsentRequired);
        Assert.False(h.ViewModel.IsConsentReminderVisible);
        Assert.False(h.ViewModel.CanStart);
        Assert.False(h.ViewModel.StartCommand.CanExecute(null));

        int savesBefore = h.Settings.SaveCount;
        h.ViewModel.AcceptConsentCommand.Execute(null);

        Assert.False(h.ViewModel.IsConsentRequired);
        Assert.True(h.ViewModel.IsConsentReminderVisible);
        Assert.True(h.ViewModel.CanStart);
        Assert.True(h.Settings.Stored.ConsentAcknowledged);
        Assert.Equal(savesBefore + 1, h.Settings.SaveCount);
    }

    [Fact]
    public async Task ConsentReminder_HiddenWhileRecording_AndShownAgainWhenReady()
    {
        await using var h = new VmHarness(settings: new InMemorySettingsService(BaseSettings()));
        MainWindowViewModel vm = h.ViewModel;

        Assert.True(vm.IsConsentReminderVisible);
        await StartAndWaitForRecordingAsync(h);
        Assert.False(vm.IsConsentReminderVisible);

        await StopAndWaitAsync(h);
        Assert.True(vm.IsConsentReminderVisible);

        await StartAndWaitForRecordingAsync(h);
        Assert.False(vm.IsConsentReminderVisible);
        await StopAndWaitAsync(h);
    }

    // Speaker capture mode (R22)

    [Fact]
    public async Task SwitchingToMicrophoneMode_DisablesSystemSourceAndSeparateTracks_AndPersists()
    {
        await using var h = new VmHarness(settings: new InMemorySettingsService(BaseSettings()));
        MainWindowViewModel vm = h.ViewModel;
        await vm.InitializeAsync();

        Assert.True(vm.IsSystemAudioMode);
        Assert.Equal(3, vm.OutputModes.Count);
        Assert.Equal(OutputMode.Separate, vm.EffectiveOutputMode);

        vm.IsMicrophoneModeSelected = true;

        Assert.True(vm.IsMicrophoneMode);
        Assert.False(vm.IsSystemAudioMode);
        Assert.Equal(SpeakerCaptureMode.Microphone, h.Settings.Stored.SpeakerCaptureMode);
        Assert.True(vm.MicrophoneEnabled);
        Assert.False(vm.IsMicrophoneToggleEnabled);
        Assert.False(vm.IsSystemSourceEnabled);
        Assert.False(vm.IsSystemSourceRadioEnabled);
        Assert.False(vm.IsAppsEnabled);
        Assert.Equal(OutputMode.Mixed, vm.EffectiveOutputMode);
        Assert.Single(vm.OutputModes);
        Assert.Equal(OutputMode.Mixed, vm.OutputModes[0].Value);
        Assert.Equal(OutputMode.Mixed, vm.SelectedOutputModeChoice?.Value);

        // Separate tracks cannot be picked while in microphone mode.
        vm.SelectedOutputModeChoice = new Choice<OutputMode>(OutputMode.Separate, "Separate tracks");
        Assert.Equal(OutputMode.Mixed, vm.EffectiveOutputMode);
        Assert.Equal(OutputMode.Separate, h.Settings.Stored.OutputMode);

        // System/app source cannot be chosen while in microphone mode.
        vm.IsScopeApplicationSelected = true;
        Assert.False(vm.IsScopeApplicationSelected);
        Assert.False(vm.IsScopeSystemSelected);

        // The mode survives a restart.
        var restarted = new MainWindowViewModel(h.Backend, h.Settings, h.Shell, h.Probe);
        await using (restarted)
        {
            Assert.True(restarted.IsMicrophoneMode);
            Assert.Equal(OutputMode.Mixed, restarted.EffectiveOutputMode);
            Assert.Equal(OutputMode.Separate, h.Settings.Stored.OutputMode);
        }
    }

    [Fact]
    public async Task SwitchingBackToSystemAudio_RestoresSavedOutputModeAndMicrophoneToggle()
    {
        AppSettings initial = BaseSettings();
        initial.OutputMode = OutputMode.Both;
        initial.MicrophoneEnabled = false;
        await using var h = new VmHarness(settings: new InMemorySettingsService(initial));
        MainWindowViewModel vm = h.ViewModel;

        vm.SelectedSpeakerMode = SpeakerCaptureMode.Microphone;
        Assert.True(vm.MicrophoneEnabled);
        Assert.Single(vm.OutputModes);
        Assert.Equal(OutputMode.Mixed, vm.EffectiveOutputMode);

        vm.SelectedSpeakerMode = SpeakerCaptureMode.SystemAudio;

        Assert.False(vm.MicrophoneEnabled);
        Assert.Equal(3, vm.OutputModes.Count);
        Assert.Equal(OutputMode.Both, vm.EffectiveOutputMode);
        Assert.True(vm.MicrophoneEnabled == false);
        Assert.True(vm.IsMicrophoneToggleEnabled);
        Assert.True(vm.IsSystemSourceEnabled);
    }

    [Fact]
    public async Task MicrophoneMode_RecordsOneMicrophoneMixedTrack()
    {
        await using var h = new VmHarness(settings: new InMemorySettingsService(BaseSettings()));
        MainWindowViewModel vm = h.ViewModel;
        await vm.InitializeAsync();
        vm.SelectedSpeakerMode = SpeakerCaptureMode.Microphone;

        await StartAndWaitForRecordingAsync(h);
        Assert.Equal(RecordingState.Recording, vm.State);
        Assert.Equal(RecordingSourceKind.Microphone, h.Backend.CreatedSources.Single().Kind);
        Assert.Single(vm.Tracks);
        await StopAndWaitAsync(h);

        Assert.True(vm.LastResult?.Succeeded);
        Assert.Single(vm.LastResult!.OutputPaths);
    }

    // Source and app selection

    [Fact]
    public async Task AppList_LoadsActiveApps_SupportsRefresh_AndShowsEmptyState()
    {
        await using var h = new VmHarness(settings: new InMemorySettingsService(BaseSettings()));
        MainWindowViewModel vm = h.ViewModel;
        await vm.InitializeAsync();
        vm.IsScopeApplicationSelected = true;

        await Wait.UntilAsync(() => vm.Apps.Count == 2, what: "apps to load");
        Assert.Equal("Fake Player A", vm.Apps[0].Name);
        Assert.True(vm.IsAppsEnabled);
        Assert.Contains("2 apps", vm.AppsStatus);

        AppChoice chosen = vm.Apps[1];
        vm.SelectedApp = chosen;
        Assert.Equal("fake-b", h.Settings.Stored.DefaultApplicationId);

        h.Backend.ApplicationAvailable = false;
        await vm.RefreshAppsCommand.ExecuteAsync(null);

        Assert.Single(vm.Apps);
        Assert.Same(chosen, vm.Apps[0]);
        Assert.Same(chosen, vm.SelectedApp);
        Assert.False(chosen.IsPlaying);
        Assert.Contains("Not playing audio right now", chosen.Detail);
        Assert.Contains("No apps are playing audio right now", vm.AppsStatus);
        Assert.True(vm.HasAppsStatus);
    }

    [Fact]
    public async Task Start_WithAppScopeButNoSelectedApp_ShowsClearErrorAndStaysIdle()
    {
        await using var h = new VmHarness(settings: new InMemorySettingsService(BaseSettings()));
        MainWindowViewModel vm = h.ViewModel;
        await vm.InitializeAsync();
        h.Backend.ApplicationAvailable = false;
        vm.IsScopeApplicationSelected = true;
        await Wait.UntilAsync(() => vm.AppsStatus.Contains("No apps"), what: "empty apps state");
        vm.MicrophoneEnabled = false;

        await vm.StartCommand.ExecuteAsync(null);

        Assert.Equal(RecordingState.Idle, vm.State);
        Assert.True(vm.HasError);
        Assert.Contains("No app is selected", vm.ErrorMessage);
        Assert.Empty(h.Backend.CreatedSources);
    }

    [Fact]
    public async Task Start_WithAllSourcesDisabled_AsksForSource()
    {
        await using var h = new VmHarness(settings: new InMemorySettingsService(BaseSettings()));
        MainWindowViewModel vm = h.ViewModel;
        vm.MicrophoneEnabled = false;
        vm.IsScopeNoneSelected = true;

        await vm.StartCommand.ExecuteAsync(null);

        Assert.Equal(RecordingState.Idle, vm.State);
        Assert.Contains("Choose whole system audio", vm.ErrorMessage);
    }

    // Recording flow, pause/resume, stop, open folder

    [Fact]
    public async Task SystemAndMicrophone_RecordsSeparateTracks_PauseResume_AndOpenFolder()
    {
        await using var h = new VmHarness(settings: new InMemorySettingsService(BaseSettings()));
        MainWindowViewModel vm = h.ViewModel;
        await vm.InitializeAsync();

        await StartAndWaitForRecordingAsync(h);
        await Wait.UntilAsync(() => vm.Tracks.Count == 2 && vm.Tracks.All(t => t.Level > 0), what: "two live tracks");

        Assert.True(vm.IsIndicatorVisible);
        Assert.True(vm.IsRecording);
        Assert.Contains("Recording", vm.WindowTitle);
        Assert.False(vm.CanEditSettings);
        Assert.False(vm.IsModeSelectionEnabled);
        Assert.False(vm.IsSystemSourceEnabled);
        Assert.False(vm.IsFormatEnabled);
        Assert.False(vm.IsOutputModeEnabled);
        Assert.False(vm.IsMicrophoneToggleEnabled);
        Assert.False(vm.StartCommand.CanExecute(null));
        Assert.True(vm.PauseCommand.CanExecute(null));
        Assert.False(vm.ResumeCommand.CanExecute(null));
        Assert.True(vm.StopCommand.CanExecute(null));

        // Changes that are locked during recording are ignored.
        vm.SelectedFormatChoice = vm.FormatOptions.First(f => f.Value == RecordingFormat.Wav);
        vm.IsMicrophoneModeSelected = true;
        Assert.True(vm.IsSystemAudioMode);

        await vm.PauseCommand.ExecuteAsync(null);
        await Wait.UntilAsync(() => vm.State == RecordingState.Paused, what: "pause");
        Assert.True(vm.IsPaused);
        Assert.Contains("Paused", vm.WindowTitle);
        Assert.True(vm.ResumeCommand.CanExecute(null));
        Assert.False(vm.PauseCommand.CanExecute(null));

        await vm.ResumeCommand.ExecuteAsync(null);
        await Wait.UntilAsync(() => vm.State == RecordingState.Recording, what: "resume");

        await StopAndWaitAsync(h);

        Assert.True(vm.LastResult?.Succeeded);
        Assert.Equal(2, vm.LastResult!.OutputPaths.Count);
        Assert.All(vm.LastResult.OutputPaths, p => Assert.True(File.Exists(p)));
        Assert.True(vm.HasResult);
        Assert.Contains("Saved 2 file(s)", vm.ResultMessage);
        Assert.True(vm.CanEditSettings);
        Assert.False(vm.IsIndicatorVisible);
        Assert.True(vm.StartCommand.CanExecute(null));

        vm.OpenSaveFolderCommand.Execute(null);
        Assert.Equal(h.Folder.Path, h.Shell.OpenedFolders.Single());
    }

    [Fact]
    public async Task Stop_ClearsWarningAndZeroSignalState()
    {
        await using var h = new VmHarness(
            backend: new FakeAudioCaptureBackend(new FakeBackendOptions(Silent: true, MicrophoneIsBuiltIn: true)),
            settings: new InMemorySettingsService(BaseSettings()),
            silenceSeconds: 0.25,
            zeroSignalSeconds: 0.2);
        MainWindowViewModel vm = h.ViewModel;

        await StartAndWaitForRecordingAsync(h);
        await Wait.UntilAsync(() => vm.ZeroSignalMessage is not null && vm.WarningMessage is not null, what: "silence and zero-signal warnings");

        await StopAndWaitAsync(h);

        Assert.Null(vm.WarningMessage);
        Assert.Null(vm.ZeroSignalMessage);
    }

    private static FakeAudioCaptureBackend LoudBackend(Func<long, double> micAmplitudeAtFrame) =>
        new(new FakeBackendOptions(
            SystemToneHz: 440,
            MicrophoneToneHz: 220,
            Amplitude: 0.2,
            AmplitudeCeiling: 2.0,
            AmplitudeAtFrame: (kind, frame) => kind == RecordingSourceKind.Microphone ? micAmplitudeAtFrame(frame) : 0.2,
            BlockFrames: 4800,
            IntervalMilliseconds: 10,
            MicrophoneIsBuiltIn: true,
            RetryRefusedWrites: true));

    [Fact]
    public async Task LoudMicrophoneWarning_StaysAcrossPause_DoesNotOfferSwitch_AndAddsStopLine()
    {
        await using var h = new VmHarness(
            backend: LoudBackend(frame => frame < 5 * 48000 ? 1.5 : 0.2),
            settings: new InMemorySettingsService(BaseSettings()),
            silenceSeconds: 30,
            zeroSignalSeconds: 30);
        MainWindowViewModel vm = h.ViewModel;

        await StartAndWaitForRecordingAsync(h);
        await Wait.UntilAsync(() => vm.WarningMessage?.Contains("The microphone is too loud", StringComparison.Ordinal) == true, what: "loud microphone warning");
        Assert.True(vm.HasMicrophoneTooLoudWarning);
        Assert.False(vm.CanOfferSwitchToMicrophone);
        Assert.False(vm.ShowSwitchToMicrophoneOffer);
        Assert.Equal(RecordingState.Recording, vm.State);

        vm.PauseCommand.Execute(null);
        await Wait.UntilAsync(() => vm.State == RecordingState.Paused, what: "pause");
        Assert.True(vm.HasMicrophoneTooLoudWarning);
        Assert.Contains("The microphone is too loud", vm.WarningMessage);
        vm.ResumeCommand.Execute(null);
        await Wait.UntilAsync(() => vm.State == RecordingState.Recording, what: "resume");
        Assert.True(vm.HasMicrophoneTooLoudWarning);

        await StopAndWaitAsync(h);
        Assert.Null(vm.WarningMessage);
        Assert.False(vm.HasMicrophoneTooLoudWarning);
        Assert.Contains("The microphone was too loud in parts of this recording.", vm.ResultMessage);
    }

    [Fact]
    public async Task LoudMicrophoneWarning_ClearsAfterTenCleanWindows_AndDismissWorks()
    {
        await using var h = new VmHarness(
            backend: LoudBackend(frame => frame < 5 * 48000 ? 1.5 : 0.2),
            settings: new InMemorySettingsService(BaseSettings()),
            silenceSeconds: 30,
            zeroSignalSeconds: 30);
        MainWindowViewModel vm = h.ViewModel;

        await StartAndWaitForRecordingAsync(h);
        await Wait.UntilAsync(() => vm.HasMicrophoneTooLoudWarning, what: "loud microphone warning");
        await Wait.UntilAsync(() => !vm.HasMicrophoneTooLoudWarning, 5_000, "warning cleared after clean windows");
        Assert.Equal(RecordingState.Recording, vm.State);
        await StopAndWaitAsync(h);
        Assert.Contains("The microphone was too loud in parts of this recording.", vm.ResultMessage);

        await using var h2 = new VmHarness(
            backend: LoudBackend(_ => 1.5),
            settings: new InMemorySettingsService(BaseSettings()),
            silenceSeconds: 30,
            zeroSignalSeconds: 30);
        MainWindowViewModel vm2 = h2.ViewModel;
        await StartAndWaitForRecordingAsync(h2);
        await Wait.UntilAsync(() => vm2.HasMicrophoneTooLoudWarning, what: "second loud warning");
        vm2.DismissMicrophoneTooLoudWarningCommand.Execute(null);
        Assert.False(vm2.HasMicrophoneTooLoudWarning);
        Assert.Null(vm2.WarningMessage);
        await StopAndWaitAsync(h2);
        Assert.Contains("The microphone was too loud in parts of this recording.", vm2.ResultMessage);
        await StartAndWaitForRecordingAsync(h2);
        Assert.False(vm2.HasMicrophoneTooLoudWarning);
        Assert.Null(vm2.WarningMessage);
        await StopAndWaitAsync(h2);
    }

    [Fact]
    public async Task LoudMicrophoneWarning_IsShownWithDiskWarning()
    {
        var disk = new FakeDiskSpaceProvider();
        await using var h = new VmHarness(
            backend: LoudBackend(_ => 1.5),
            settings: new InMemorySettingsService(BaseSettings()),
            silenceSeconds: 30,
            zeroSignalSeconds: 30,
            diskSpace: disk,
            lowDiskWarnBytes: 200L * 1024 * 1024,
            lowDiskStopBytes: 20L * 1024 * 1024,
            diskCheckInterval: TimeSpan.FromMilliseconds(40));
        MainWindowViewModel vm = h.ViewModel;

        await StartAndWaitForRecordingAsync(h);
        await Wait.UntilAsync(() => vm.WarningMessage?.Contains("The microphone is too loud", StringComparison.Ordinal) == true, what: "loud warning");
        disk.AvailableBytes = 150L * 1024 * 1024;
        await Wait.UntilAsync(() => vm.WarningMessage?.Contains("Disk space is low", StringComparison.OrdinalIgnoreCase) == true, 3_000, "disk warning");
        Assert.Contains("The microphone is too loud", vm.WarningMessage);
        Assert.Contains("Disk space is low", vm.WarningMessage);
        Assert.Equal(RecordingState.Recording, vm.State);
        await StopAndWaitAsync(h);
    }

    [Fact]
    public async Task NormalRecording_ResultMessage_DoesNotMentionLoudMicrophone()
    {
        await using var h = new VmHarness(settings: new InMemorySettingsService(BaseSettings()));
        MainWindowViewModel vm = h.ViewModel;
        await StartAndWaitForRecordingAsync(h);
        await Task.Delay(150);
        await StopAndWaitAsync(h);
        Assert.DoesNotContain("The microphone was too loud", vm.ResultMessage);
    }

    // Silence warning and switch offer (R13, R22)

    [Fact]
    public async Task SilentLoopback_RaisesWarningWithSwitchOffer_AndStopsIntoMicrophoneMode()
    {
        await using var h = new VmHarness(
            backend: new FakeAudioCaptureBackend(new FakeBackendOptions(Silent: true)),
            settings: new InMemorySettingsService(BaseSettings()),
            silenceSeconds: 0.25,
            zeroSignalSeconds: 10);
        h.Probe.Device = new OutputDeviceInfo("Test Speakers", OutputDeviceKind.Speakers);
        MainWindowViewModel vm = h.ViewModel;
        await vm.InitializeAsync();

        await StartAndWaitForRecordingAsync(h);
        await Wait.UntilAsync(() => vm.WarningMessage is not null, what: "silence warning");

        Assert.Contains("No audio has been detected", vm.WarningMessage);
        Assert.True(vm.CanOfferSwitchToMicrophone);
        Assert.True(vm.ShowSwitchToMicrophoneOffer);
        Assert.Contains("Stop and switch", vm.SwitchToMicrophoneLabel);
        // Never switches by itself.
        Assert.True(vm.IsSystemAudioMode);

        await vm.SwitchToMicrophoneCommand.ExecuteAsync(null);
        await Wait.UntilAsync(() => vm.State is RecordingState.Completed or RecordingState.Idle && vm.IsMicrophoneMode, what: "stop and switch");

        Assert.True(vm.IsMicrophoneMode);
        Assert.Equal(SpeakerCaptureMode.Microphone, h.Settings.Stored.SpeakerCaptureMode);
        Assert.Contains("Switched to microphone mode", vm.NoticeMessage);
    }

    [Fact]
    public async Task SilenceOffer_NotShownInErrorBanner_AndClearedWhenRecordingEndsNormally()
    {
        await using VmHarness h = await SilentHarnessAsync(microphoneEnabled: false, OutputDeviceKind.Speakers);
        MainWindowViewModel vm = h.ViewModel;

        await StartAndWaitForRecordingAsync(h);
        await Wait.UntilAsync(() => vm.CanOfferSwitchToMicrophone, what: "silence switch offer");
        Assert.True(vm.ShowSwitchToMicrophoneOffer);
        Assert.False(vm.CanOfferSwitchInErrorBanner);

        await StopAndWaitAsync(h);

        Assert.False(vm.ShowSwitchToMicrophoneOffer);
        Assert.False(vm.CanOfferSwitchToMicrophone);
        Assert.False(vm.CanOfferSwitchInErrorBanner);
    }

    [Fact]
    public async Task SwitchOffer_ShownInErrorBanner_OnlyAfterFailedSystemAudioStart()
    {
        await using var h = new VmHarness(settings: new InMemorySettingsService(BaseSettings()));
        h.Probe.Device = new OutputDeviceInfo("Test Speakers", OutputDeviceKind.Speakers);
        MainWindowViewModel vm = h.ViewModel;
        await vm.InitializeAsync();
        h.Backend.NextCreateFailure = new CaptureUnavailableException("System audio capture is unavailable right now.");

        await vm.StartCommand.ExecuteAsync(null);

        Assert.NotNull(vm.ErrorMessage);
        Assert.True(vm.ShowSwitchToMicrophoneOffer);
        Assert.True(vm.CanOfferSwitchInErrorBanner);

        vm.DismissErrorCommand.Execute(null);
        Assert.False(vm.ShowSwitchToMicrophoneOffer);
        Assert.False(vm.CanOfferSwitchInErrorBanner);
    }

    [Fact]
    public async Task MicrophoneMeter_FollowsCurrentDeviceName_WhenTheDeviceChanges()
    {
        await using var h = new VmHarness(settings: new InMemorySettingsService(BaseSettings()));
        await h.ViewModel.InitializeAsync();
        await StartAndWaitForRecordingAsync(h);
        await Wait.UntilAsync(() => h.ViewModel.Tracks.Any(t => t.Key == "microphone"), what: "microphone meter");
        TrackLevelViewModel track = h.ViewModel.Tracks.Single(t => t.Key == "microphone");
        FakeAudioSource microphoneSource = h.Backend.CreatedSources.Last(s => s.Kind == RecordingSourceKind.Microphone);

        microphoneSource.SimulateMicrophoneFallback("Built-in Microphone", isBuiltIn: true);
        await Wait.UntilAsync(() => track.DisplayName == "Built-in Microphone", what: "meter to show the built-in microphone");

        microphoneSource.SimulateMicrophoneFallback("Tay Zar's AirPods Pro", isBuiltIn: false);
        await Wait.UntilAsync(() => track.DisplayName == "Tay Zar's AirPods Pro", what: "meter to show the AirPods again");
    }

    [Fact]
    public async Task Start_ClearsPreviousNotice()
    {
        await using var h = new VmHarness(settings: new InMemorySettingsService(BaseSettings()));
        h.Probe.Device = new OutputDeviceInfo("Test Output", OutputDeviceKind.Speakers);
        MainWindowViewModel vm = h.ViewModel;
        h.Backend.NextCreateFailure = new CaptureUnavailableException("System audio recording permission was denied.");
        await vm.StartCommand.ExecuteAsync(null);
        await vm.SwitchToMicrophoneCommand.ExecuteAsync(null);
        Assert.Contains("Switched to microphone mode", vm.NoticeMessage);

        await StartAndWaitForRecordingAsync(h);
        Assert.Null(vm.NoticeMessage);

        await StopAndWaitAsync(h);
        Assert.Null(vm.NoticeMessage);
    }

    [Fact]
    public async Task StartFailure_PermissionDenied_ShowsSystemSettingsLinkAndOffersMicrophoneMode()
    {
        await using var h = new VmHarness(settings: new InMemorySettingsService(BaseSettings()));
        h.Probe.Device = new OutputDeviceInfo("Test Output", OutputDeviceKind.Speakers);
        MainWindowViewModel vm = h.ViewModel;
        vm.MicrophoneEnabled = false;
        await vm.InitializeAsync();
        h.Backend.NextCreateFailure = new CaptureUnavailableException("System audio recording permission was denied. Open System Settings to allow it.");

        await vm.StartCommand.ExecuteAsync(null);

        Assert.Equal(RecordingState.Idle, vm.State);
        Assert.True(vm.HasError);
        Assert.True(vm.IsPermissionError);
        Assert.True(vm.ShowAudioSettingsLink);
        Assert.False(vm.ShowMicrophoneSettingsLink);
        Assert.True(vm.ShowPermissionLinks);
        Assert.True(vm.CanOfferSwitchToMicrophone);
        Assert.True(vm.IsSystemAudioMode);
        Assert.False(vm.ShowEchoWarning);

        vm.OpenAudioSettingsCommand.Execute(null);
        Assert.Equal([false], h.Shell.OpenedSettings);

        await vm.SwitchToMicrophoneCommand.ExecuteAsync(null);

        Assert.True(vm.IsMicrophoneMode);
        Assert.False(vm.HasError);
        Assert.False(vm.IsPermissionError);
        Assert.Contains("Switched to microphone mode", vm.NoticeMessage);
        Assert.True(vm.CanStart);
    }

    [Fact]
    public async Task StartFailure_UnavailableLoopback_OffersMicrophoneModeButKeepsError()
    {
        await using var h = new VmHarness(settings: new InMemorySettingsService(BaseSettings()));
        h.Probe.Device = new OutputDeviceInfo("Test Output", OutputDeviceKind.Speakers);
        MainWindowViewModel vm = h.ViewModel;
        h.Backend.NextCreateFailure = new CaptureUnavailableException("System audio capture is unavailable right now.");

        await vm.StartCommand.ExecuteAsync(null);

        Assert.True(vm.HasError);
        Assert.False(vm.IsPermissionError);
        Assert.False(vm.ShowPermissionLinks);
        Assert.True(vm.CanOfferSwitchToMicrophone);
    }

    [Fact]
    public async Task StartFailure_MicrophonePermission_ShowsMicrophoneSettingsLink()
    {
        await using var h = new VmHarness(settings: new InMemorySettingsService(BaseSettings()));
        h.Probe.Device = new OutputDeviceInfo("Test Output", OutputDeviceKind.Speakers);
        MainWindowViewModel vm = h.ViewModel;
        vm.IsScopeNoneSelected = true;
        h.Backend.NextCreateFailure = new CaptureUnavailableException("Microphone permission was denied.");

        await vm.StartCommand.ExecuteAsync(null);

        Assert.True(vm.IsPermissionError);
        Assert.True(vm.ShowMicrophoneSettingsLink);
        Assert.False(vm.ShowAudioSettingsLink);
        Assert.False(vm.CanOfferSwitchToMicrophone);

        vm.OpenMicrophoneSettingsCommand.Execute(null);
        Assert.Equal([true], h.Shell.OpenedSettings);
        vm.DismissErrorCommand.Execute(null);
        Assert.False(vm.HasError);
        Assert.False(vm.IsPermissionError);
    }

    // Zero-signal microphone warning (R22)

    [Fact]
    public async Task SilentMicrophone_ShowsClamshellZeroSignalWarning_AndClearsWhenSignalReturns()
    {
        await using var h = new VmHarness(
            backend: new FakeAudioCaptureBackend(new FakeBackendOptions(Silent: true, MicrophoneIsBuiltIn: true)),
            settings: new InMemorySettingsService(BaseSettings()),
            silenceSeconds: 10,
            zeroSignalSeconds: 0.2);
        MainWindowViewModel vm = h.ViewModel;
        vm.SelectedSpeakerMode = SpeakerCaptureMode.Microphone;

        await StartAndWaitForRecordingAsync(h);
        await Wait.UntilAsync(() => vm.ZeroSignalMessage is not null, what: "zero-signal warning");

        Assert.Contains("lid closed", vm.ZeroSignalMessage);
        Assert.Contains("built-in microphone", vm.ZeroSignalMessage);
        Assert.True(vm.HasWarningBanner);
        await StopAndWaitAsync(h);
    }

    [Fact]
    public async Task SilentExternalMicrophone_ShowsNoClamshellWarning()
    {
        await using var h = new VmHarness(
            backend: new FakeAudioCaptureBackend(new FakeBackendOptions(Silent: true, MicrophoneIsBuiltIn: false)),
            settings: new InMemorySettingsService(BaseSettings()),
            silenceSeconds: 10,
            zeroSignalSeconds: 0.2);
        MainWindowViewModel vm = h.ViewModel;
        vm.SelectedSpeakerMode = SpeakerCaptureMode.Microphone;

        await StartAndWaitForRecordingAsync(h);
        await Task.Delay(800);

        Assert.Null(vm.ZeroSignalMessage);
        Assert.Contains(vm.Tracks, t => t.IsMicrophone && t.ZeroSignal);
        await StopAndWaitAsync(h);
    }

    [Fact]
    public async Task SilentBuiltInMicrophone_ZeroSignalWarningWaitsAboutTwoSeconds()
    {
        await using var h = new VmHarness(
            backend: new FakeAudioCaptureBackend(new FakeBackendOptions(Silent: true, MicrophoneIsBuiltIn: true)),
            settings: new InMemorySettingsService(BaseSettings()),
            silenceSeconds: 10);
        MainWindowViewModel vm = h.ViewModel;
        vm.SelectedSpeakerMode = SpeakerCaptureMode.Microphone;

        var started = DateTime.UtcNow;
        await StartAndWaitForRecordingAsync(h);
        await Task.Delay(500);

        Assert.Null(vm.ZeroSignalMessage);
        await Wait.UntilAsync(() => vm.ZeroSignalMessage is not null, what: "zero-signal warning after about two seconds");
        Assert.True(DateTime.UtcNow - started >= TimeSpan.FromSeconds(1.5));
        await StopAndWaitAsync(h);
    }

    [Fact]
    public async Task MicrophoneWithSignal_ShowsNoZeroSignalWarning()
    {
        AppSettings settings = BaseSettings();
        settings.SpeakerCaptureMode = SpeakerCaptureMode.Microphone;
        await using var h = new VmHarness(new FakeAudioCaptureBackend(new FakeBackendOptions()), settings: new InMemorySettingsService(settings));
        MainWindowViewModel vm = h.ViewModel;

        await StartAndWaitForRecordingAsync(h);
        await Task.Delay(500);

        Assert.Null(vm.ZeroSignalMessage);
        await StopAndWaitAsync(h);
    }

    // Echo warning (R22)

    [Fact]
    public async Task SpeakersOutput_WithMicrophone_InSystemAudioMode_ShowsEchoWarning()
    {
        var probe = new FakeOutputDeviceProbe { Device = new("Built-in Speakers", OutputDeviceKind.Speakers) };
        await using var h = new VmHarness(probe: probe, settings: new InMemorySettingsService(BaseSettings()));
        MainWindowViewModel vm = h.ViewModel;

        await vm.InitializeAsync();

        Assert.True(vm.ShowEchoWarning);
        Assert.Contains("headphones", vm.EchoWarningText, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("Speakers", vm.OutputDeviceLabel);

        probe.Device = new("Headphones", OutputDeviceKind.Headphones);
        await vm.RefreshOutputDeviceCommand.ExecuteAsync(null);
        Assert.False(vm.ShowEchoWarning);
        Assert.Contains("Headphones", vm.OutputDeviceLabel);

        probe.Device = new("Built-in Speakers", OutputDeviceKind.Speakers);
        await vm.RefreshOutputDeviceCommand.ExecuteAsync(null);
        vm.MicrophoneEnabled = false;
        Assert.False(vm.ShowEchoWarning);

        vm.MicrophoneEnabled = true;
        vm.SelectedSpeakerMode = SpeakerCaptureMode.Microphone;
        Assert.False(vm.ShowEchoWarning);
    }

    [Fact]
    public async Task UnknownOutputDevice_ShowsNoEchoWarningAndNoLabel()
    {
        var probe = new FakeOutputDeviceProbe { Device = new(null, OutputDeviceKind.Unknown) };
        await using var h = new VmHarness(probe: probe, settings: new InMemorySettingsService(BaseSettings()));
        await h.ViewModel.InitializeAsync();

        Assert.False(h.ViewModel.ShowEchoWarning);
        Assert.False(h.ViewModel.HasOutputDeviceLabel);
    }

    // Microphones

    [Fact]
    public async Task Initialize_LoadsMicrophonesAndSelectsDefault()
    {
        await using var h = new VmHarness(settings: new InMemorySettingsService(BaseSettings()));
        MainWindowViewModel vm = h.ViewModel;

        await vm.InitializeAsync();

        Assert.Single(vm.Microphones);
        Assert.Equal("Fake Microphone", vm.SelectedMicrophone?.Name);
        Assert.False(vm.HasMicrophoneStatus);
    }

    // Format, bitrate, output summary

    [Fact]
    public async Task FormatSelection_SwitchesBitrateLists_AndSavesSettings()
    {
        await using var h = new VmHarness(settings: new InMemorySettingsService(BaseSettings()));
        MainWindowViewModel vm = h.ViewModel;

        Assert.False(vm.IsBitrateVisible);
        Assert.Contains("WAV", vm.OutputSummary);

        vm.SelectedFormatChoice = vm.FormatOptions.First(f => f.Value == RecordingFormat.Mp3);
        Assert.True(vm.IsMp3Selected);
        Assert.True(vm.IsBitrateVisible);
        Assert.Equal(RecordingFormat.Mp3, h.Settings.Stored.Format);
        Assert.Contains(vm.BitrateChoices, c => c.Value == 192);
        Assert.DoesNotContain(vm.BitrateChoices, c => c.Value > 320);

        vm.SelectedBitrateChoice = vm.BitrateChoices.First(c => c.Value == 256);
        Assert.Equal(256, h.Settings.Stored.Mp3BitrateKbps);
        Assert.Contains("MP3 256 kbps", vm.OutputSummary);

        vm.SelectedFormatChoice = vm.FormatOptions.First(f => f.Value == RecordingFormat.Opus);
        Assert.True(vm.IsOpusSelected);
        Assert.Contains(vm.BitrateChoices, c => c.Value == 64);
        vm.SelectedBitrateChoice = vm.BitrateChoices.First(c => c.Value == 96);
        Assert.Equal(96, h.Settings.Stored.OpusBitrateKbps);
        Assert.Equal(256, h.Settings.Stored.Mp3BitrateKbps);
        Assert.Contains("Opus 96 kbps", vm.OutputSummary);

        vm.SelectedFormatChoice = vm.FormatOptions.First(f => f.Value == RecordingFormat.Wav);
        Assert.False(vm.IsBitrateVisible);
    }

    [Fact]
    public async Task MissingSaveFolder_ShowsClearError()
    {
        AppSettings initial = BaseSettings();
        using var missing = new TestFolder();
        initial.SaveFolder = Path.Combine(missing.Path, "does-not-exist");
        // VmHarness keeps an explicit SaveFolder, so the missing path is passed through unchanged.
        await using var h = new VmHarness(settings: new InMemorySettingsService(initial));
        MainWindowViewModel vm = h.ViewModel;

        await vm.StartCommand.ExecuteAsync(null);

        Assert.True(vm.HasError);
        Assert.Contains("does not exist", vm.ErrorMessage);
        Assert.Equal(RecordingState.Idle, vm.State);
    }

    // Unsupported platform

    [Fact]
    public async Task UnsupportedBackend_ShowsNoticeAndDisablesStart()
    {
        var vm = new MainWindowViewModel(
            new UnsupportedCaptureBackend(),
            new InMemorySettingsService(BaseSettings()),
            new RecordingShell(),
            new FakeOutputDeviceProbe());
        await using (vm)
        {
            Assert.False(vm.IsBackendSupported);
            Assert.False(vm.CanStart);
            Assert.False(vm.StartCommand.CanExecute(null));
            Assert.Contains("not supported", vm.BackendNotice, StringComparison.OrdinalIgnoreCase);
            await vm.InitializeAsync();
            Assert.Empty(vm.Microphones);
            await vm.StartCommand.ExecuteAsync(null);
            Assert.Equal(RecordingState.Idle, vm.State);
        }
    }

    // MP3 conversion path

    [Fact]
    public async Task Mp3Recording_ConvertsOnStop_WhenEncoderIsAvailable()
    {
        AppSettings settings = BaseSettings();
        settings.Format = RecordingFormat.Mp3;
        settings.Mp3BitrateKbps = 192;
        await using var h = new VmHarness(settings: new InMemorySettingsService(settings));
        MainWindowViewModel vm = h.ViewModel;

        await StartAndWaitForRecordingAsync(h);
        await Task.Delay(400);
        await StopAndWaitAsync(h);
        await Wait.UntilAsync(() => vm.LastResult is not null, what: "result");

        Assert.True(vm.LastResult!.Succeeded, vm.LastResult.Error?.Message ?? vm.LastResult.Message);
        Assert.Contains(vm.LastResult.OutputPaths, p => p.EndsWith(".mp3", StringComparison.OrdinalIgnoreCase));
        Assert.All(vm.LastResult.OutputPaths, p => Assert.True(File.Exists(p)));
        Assert.Contains(".mp3", vm.ResultMessage);
    }

    // UI milestone 2: settings

    [Fact]
    public async Task Settings_ChooseSaveFolder_Persists_AndResetRestoresDefault()
    {
        using var folder = new TestFolder();
        var shell = new RecordingShell { FolderToPick = folder.Path };
        await using var h = new VmHarness(settings: new InMemorySettingsService(BaseSettings()), shell: shell);
        MainWindowViewModel vm = h.ViewModel;
        await vm.InitializeAsync();

        await vm.ChooseSaveFolderCommand.ExecuteAsync(null);
        Assert.Equal(folder.Path, vm.SaveFolder);
        Assert.Equal(folder.Path, h.Settings.Stored.SaveFolder);
        Assert.False(vm.IsSaveFolderMissing);

        vm.ResetSaveFolderCommand.Execute(null);
        Assert.Equal(new AppSettings().GetEffectiveSaveFolder(), vm.SaveFolder);
        Assert.NotEqual(folder.Path, vm.SaveFolder);
    }

    [Fact]
    public async Task Start_WithMissingSaveFolder_ShowsErrorAndOffersChangeFolder()
    {
        string gone;
        using (var missing = new TestFolder())
            gone = missing.Path;
        AppSettings settings = BaseSettings();
        settings.SaveFolder = gone;
        var shell = new RecordingShell();
        await using var h = new VmHarness(settings: new InMemorySettingsService(settings), shell: shell);
        MainWindowViewModel vm = h.ViewModel;
        await vm.InitializeAsync();

        Assert.True(vm.IsSaveFolderMissing);
        Assert.True(vm.ShowChangeSaveFolderAction);

        await vm.StartCommand.ExecuteAsync(null);
        Assert.Equal(RecordingState.Idle, vm.State);
        Assert.Contains("save folder", vm.ErrorMessage, StringComparison.OrdinalIgnoreCase);
        Assert.True(vm.ShowChangeSaveFolderAction);

        using var replacement = new TestFolder();
        shell.FolderToPick = replacement.Path;
        await vm.ChooseSaveFolderCommand.ExecuteAsync(null);
        Assert.False(vm.IsSaveFolderMissing);
        Assert.False(vm.ShowChangeSaveFolderAction);
    }

    [Fact]
    public async Task Settings_FormatAndBitrate_Persist_AndBitrateOnlyShowsForCompressedFormats()
    {
        await using var h = new VmHarness(settings: new InMemorySettingsService(BaseSettings()));
        MainWindowViewModel vm = h.ViewModel;
        Assert.False(vm.IsBitrateVisible);

        vm.SelectedFormatChoice = vm.FormatOptions.First(c => c.Value == RecordingFormat.Mp3);
        Assert.True(vm.IsBitrateVisible);
        Assert.Equal(RecordingFormat.Mp3, h.Settings.Stored.Format);
        int mp3Bitrate = vm.BitrateChoices[^1].Value;
        vm.SelectedBitrateChoice = vm.BitrateChoices[^1];
        Assert.Equal(mp3Bitrate, h.Settings.Stored.Mp3BitrateKbps);

        vm.SelectedFormatChoice = vm.FormatOptions.First(c => c.Value == RecordingFormat.Opus);
        int opusBitrate = vm.BitrateChoices[^1].Value;
        vm.SelectedBitrateChoice = vm.BitrateChoices[^1];
        Assert.Equal(opusBitrate, h.Settings.Stored.OpusBitrateKbps);

        vm.SelectedFormatChoice = vm.FormatOptions.First(c => c.Value == RecordingFormat.Wav);
        Assert.False(vm.IsBitrateVisible);
    }

    // UI milestone 2: recordings list

    [Fact]
    public async Task RecordingsPage_ListsNewestFirst_WithRenameDeleteAndFolderActions()
    {
        await using var h = new VmHarness(settings: new InMemorySettingsService(BaseSettings()));
        MainWindowViewModel vm = h.ViewModel;
        string older = WriteWav(h.Folder.Path, "2026-12-01_10-00-00_system.wav");
        WriteWav(h.Folder.Path, "2026-12-02_10-00-00_system.wav");

        await vm.InitializeAsync();
        vm.ShowRecordingsPageCommand.Execute(null);

        Assert.True(vm.IsRecordingsPage);
        Assert.Equal(2, vm.Recordings.Count);
        Assert.Equal("2026-12-02_10-00-00_system.wav", vm.Recordings[0].FileName);
        Assert.Equal("2026-12-01_10-00-00_system.wav", vm.Recordings[1].FileName);
        Assert.Equal("WAV", vm.Recordings[0].Format);
        Assert.Equal("00:01", vm.Recordings[0].DurationText);
        Assert.Contains("2", vm.RecordingsSummary);
        Assert.True(vm.HasRecordings);
        Assert.False(vm.HasNoRecordings);

        vm.Recordings[0].IsSelected = true;
        Assert.True(vm.HasSelectedRecordings);
        Assert.Contains("1", vm.ConvertSelectedLabel);
        Assert.True(vm.ConvertSelectedCommand.CanExecute(null));

        vm.SelectedRecording = vm.Recordings[0];
        vm.StartRenameCommand.Execute(null);
        Assert.True(vm.IsRenameVisible);
        vm.RenameText = "renamed-check.wav";
        vm.ConfirmRename();
        Assert.False(vm.IsRenameVisible);
        Assert.Contains(vm.Recordings, r => r.FileName == "renamed-check.wav");
        Assert.True(File.Exists(Path.Combine(h.Folder.Path, "renamed-check.wav")));

        vm.SelectedRecording = vm.Recordings.First(r => r.FileName == "renamed-check.wav");
        vm.StartRenameCommand.Execute(null);
        vm.RenameText = Path.GetFileName(older);
        vm.ConfirmRename();
        Assert.True(vm.IsRenameVisible);
        Assert.NotNull(vm.RecordingsMessage);
        vm.CancelRenameCommand.Execute(null);
        Assert.False(vm.IsRenameVisible);

        vm.SelectedRecording = vm.Recordings.First(r => r.FileName == "renamed-check.wav");
        vm.RequestDeleteCommand.Execute(null);
        Assert.True(vm.IsDeleteConfirmationVisible);
        Assert.Equal("renamed-check.wav", vm.PendingDeleteFileName);
        vm.ConfirmDelete();
        Assert.False(vm.IsDeleteConfirmationVisible);
        Assert.Single(vm.Recordings);
        Assert.False(File.Exists(Path.Combine(h.Folder.Path, "renamed-check.wav")));

        vm.SelectedRecording = vm.Recordings[0];
        vm.OpenRecordingFolderCommand.Execute(null);
        Assert.Contains(h.Folder.Path, h.Shell.OpenedFolders);
    }

    [Fact]
    public async Task RecordingsList_ExcludesUnrelatedAudioFilesInSaveFolder()
    {
        await using var h = new VmHarness(settings: new InMemorySettingsService(BaseSettings()));
        MainWindowViewModel vm = h.ViewModel;
        File.WriteAllBytes(Path.Combine(h.Folder.Path, "自己紹介_ゆっくり.mp3"), [1, 2, 3]);
        File.WriteAllBytes(Path.Combine(h.Folder.Path, "my-download.wav"), [1, 2, 3]);
        WriteWav(h.Folder.Path, "2026-12-02_10-00-00_system.wav");

        await vm.InitializeAsync();
        vm.ShowRecordingsPageCommand.Execute(null);

        Assert.Equal("2026-12-02_10-00-00_system.wav", Assert.Single(vm.Recordings).FileName);
    }

    [Fact]
    public async Task RecordingLibrary_RefusesToDeleteUnrelatedFile()
    {
        string folder = Path.Combine(Path.GetTempPath(), "sar-library-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        try
        {
            string indexPath = Path.Combine(folder, ".index.json");
            string unrelated = Path.Combine(folder, "downloads_song.mp3");
            File.WriteAllBytes(unrelated, [1, 2, 3]);
            var library = new SystemAudioRecorder.App.Services.RecordingLibrary(indexPath);

            Assert.False(library.Delete(unrelated, out string? error));
            Assert.NotNull(error);
            Assert.True(File.Exists(unrelated));

            string recording = Path.Combine(folder, "2026-12-02_10-00-00_system.wav");
            File.WriteAllBytes(recording, [1, 2, 3]);
            Assert.True(library.Delete(recording, out _));
            Assert.False(File.Exists(recording));
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    [Fact]
    public async Task Delete_ActsOnCheckedItems_AndConfirmationNamesCountAndFiles()
    {
        await using var h = new VmHarness(settings: new InMemorySettingsService(BaseSettings()));
        MainWindowViewModel vm = h.ViewModel;
        WriteWav(h.Folder.Path, "2026-12-01_10-00-00_system.wav");
        WriteWav(h.Folder.Path, "2026-12-02_10-00-00_system.wav");
        WriteWav(h.Folder.Path, "2026-12-03_10-00-00_system.wav");

        await vm.InitializeAsync();
        vm.ShowRecordingsPageCommand.Execute(null);
        vm.SelectedRecording = vm.Recordings[0];
        vm.Recordings[1].IsSelected = true;
        vm.Recordings[2].IsSelected = true;

        Assert.False(vm.PlayRecordingCommand.CanExecute(null));
        Assert.False(vm.StartRenameCommand.CanExecute(null));

        vm.RequestDeleteCommand.Execute(null);
        Assert.True(vm.IsDeleteConfirmationVisible);
        Assert.Contains("2 recordings", vm.PendingDeleteFileName);
        Assert.Contains("2026-12-02_10-00-00_system.wav", vm.PendingDeleteFileName);
        Assert.Contains("2026-12-01_10-00-00_system.wav", vm.PendingDeleteFileName);
        Assert.DoesNotContain("2026-12-03_10-00-00_system.wav", vm.PendingDeleteFileName);
        vm.ConfirmDelete();

        Assert.False(File.Exists(Path.Combine(h.Folder.Path, "2026-12-02_10-00-00_system.wav")));
        Assert.False(File.Exists(Path.Combine(h.Folder.Path, "2026-12-01_10-00-00_system.wav")));
        Assert.True(File.Exists(Path.Combine(h.Folder.Path, "2026-12-03_10-00-00_system.wav")));
        Assert.Equal("2026-12-03_10-00-00_system.wav", Assert.Single(vm.Recordings).FileName);
    }

    // UI milestone 2: converter

    [Fact]
    public async Task Converter_FromRecordingsSelection_UsesSharedService_AndDeletesOriginalOnSuccess()
    {
        var fake = new FakeConversionService();
        await using var h = new VmHarness(settings: new InMemorySettingsService(BaseSettings()), conversionService: fake);
        MainWindowViewModel vm = h.ViewModel;
        WriteWav(h.Folder.Path, "2026-12-03_10-00-00_system.wav");
        WriteWav(h.Folder.Path, "2026-12-03_11-00-00_system.wav");
        await vm.InitializeAsync();
        vm.ShowRecordingsPageCommand.Execute(null);
        foreach (RecordingItemViewModel item in vm.Recordings)
            item.IsSelected = true;

        await vm.ConvertSelectedCommand.ExecuteAsync(null);

        Assert.True(vm.IsConverterPage);
        Assert.Equal(2, vm.Converter.Items.Count);
        Assert.Equal(h.Folder.Path, vm.Converter.OutputFolder);
        vm.Converter.SelectedTargetFormat = vm.Converter.TargetFormatChoices.First(c => c.Value == RecordingFormat.Mp3);
        int bitrate = vm.Converter.BitrateChoices[0].Value;
        vm.Converter.SelectedBitrate = vm.Converter.BitrateChoices[0];
        vm.Converter.DeleteOriginalAfterSuccess = true;

        await vm.Converter.StartCommand.ExecuteAsync(null);

        Assert.Equal(2, fake.Requests.Count);
        Assert.All(fake.Requests, r => Assert.Equal(RecordingFormat.Mp3, r.TargetFormat));
        Assert.All(fake.Requests, r => Assert.Equal(bitrate, r.BitrateKbps));
        Assert.All(fake.Requests, r => Assert.True(r.DeleteOriginalAfterSuccess));
        Assert.All(vm.Converter.Items, i => Assert.Equal(ConversionItemState.Succeeded, i.State));
        Assert.Empty(Directory.GetFiles(h.Folder.Path, "*.wav"));
        Assert.Equal(2, Directory.GetFiles(h.Folder.Path, "*.mp3").Length);
        Assert.True(vm.Converter.HasSummaryMessage);
    }

    [Fact]
    public async Task Converter_OneFailedFile_DoesNotStopTheRest()
    {
        var fake = new FakeConversionService();
        await using var h = new VmHarness(settings: new InMemorySettingsService(BaseSettings()), conversionService: fake);
        MainWindowViewModel vm = h.ViewModel;
        string first = WriteWav(h.Folder.Path, "a.wav");
        string second = WriteWav(h.Folder.Path, "b.wav");
        fake.Handler = (request, progress, token) =>
        {
            if (request.SourcePath.EndsWith("a.wav", StringComparison.Ordinal))
                return Task.FromResult(new ConversionResult(request.SourcePath, null, false, false, "Encoder failed."));
            string output = Path.Combine(request.OutputDirectory, Path.GetFileNameWithoutExtension(request.SourcePath) + ".mp3");
            File.WriteAllText(output, "ok");
            return Task.FromResult(new ConversionResult(request.SourcePath, output, true, false, null));
        };

        vm.OpenConverterWithFiles([first, second]);
        Assert.True(vm.IsConverterPage);
        Assert.Equal(2, vm.Converter.Items.Count);
        vm.Converter.SelectedTargetFormat = vm.Converter.TargetFormatChoices.First(c => c.Value == RecordingFormat.Mp3);

        await vm.Converter.StartCommand.ExecuteAsync(null);

        ConversionItemViewModel failed = vm.Converter.Items.Single(i => i.FileName == "a.wav");
        ConversionItemViewModel succeeded = vm.Converter.Items.Single(i => i.FileName == "b.wav");
        Assert.Equal(ConversionItemState.Failed, failed.State);
        Assert.NotNull(failed.Error);
        Assert.Equal(ConversionItemState.Succeeded, succeeded.State);
        Assert.True(vm.Converter.HasSummaryMessage);
        Assert.Contains("1", vm.Converter.SummaryMessage);
    }

    [Fact]
    public async Task Converter_Cancel_StopsRunningFile()
    {
        var fake = new FakeConversionService();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        fake.Handler = async (request, progress, token) =>
        {
            started.TrySetResult();
            try
            {
                await Task.Delay(TimeSpan.FromSeconds(30), token);
            }
            catch (OperationCanceledException)
            {
                return new ConversionResult(request.SourcePath, null, false, true, null);
            }
            return new ConversionResult(request.SourcePath, null, true, false, null);
        };
        await using var h = new VmHarness(settings: new InMemorySettingsService(BaseSettings()), conversionService: fake);
        MainWindowViewModel vm = h.ViewModel;
        string wav = WriteWav(h.Folder.Path, "cancel-me.wav");
        vm.OpenConverterWithFiles([wav]);
        vm.Converter.SelectedTargetFormat = vm.Converter.TargetFormatChoices.First(c => c.Value == RecordingFormat.Opus);

        Task running = vm.Converter.StartCommand.ExecuteAsync(null);
        await started.Task;
        Assert.True(vm.Converter.Items[0].CanCancel);
        vm.Converter.Items[0].CancelCommand.Execute(null);
        await running;

        Assert.Equal(ConversionItemState.Cancelled, vm.Converter.Items[0].State);
        Assert.True(File.Exists(wav));
    }

    // UI milestone 2: tray indicator

    [Fact]
    public async Task Tray_ShowsWhileRecording_StaysVisibleAcrossPause_AndHidesOnStop()
    {
        var tray = new FakeTrayIndicator();
        await using var h = new VmHarness(settings: new InMemorySettingsService(BaseSettings()), tray: tray);
        MainWindowViewModel vm = h.ViewModel;
        Assert.False(tray.IsVisible);

        await StartAndWaitForRecordingAsync(h);
        Assert.True(tray.IsVisible);
        Assert.Equal(1, tray.ShowCount);
        Assert.Contains("Recording", tray.LastStatusText);
        Assert.True(vm.CanHideWindowWhileRecording);

        vm.ShowRecordingsPageCommand.Execute(null);
        vm.ShowSettingsPageCommand.Execute(null);
        Assert.True(tray.IsVisible);
        Assert.Equal(0, tray.HideCount);

        await vm.PauseCommand.ExecuteAsync(null);
        Assert.True(tray.IsVisible);
        Assert.Contains("Paused", tray.LastStatusText);

        await vm.ResumeCommand.ExecuteAsync(null);
        Assert.True(tray.IsVisible);

        await StopAndWaitAsync(h);
        Assert.False(tray.IsVisible);
        Assert.Equal(1, tray.HideCount);
    }

    [Fact]
    public async Task Tray_Actions_ShowWindow_StopRecording_AndQuitCleanly()
    {
        var tray = new FakeTrayIndicator();
        await using var h = new VmHarness(settings: new InMemorySettingsService(BaseSettings()), tray: tray);
        MainWindowViewModel vm = h.ViewModel;
        int shown = 0;
        int quit = 0;
        vm.ShowMainWindowRequested += () => shown++;
        vm.QuitRequested += () => quit++;

        await StartAndWaitForRecordingAsync(h);
        tray.OnShowWindow!.Invoke();
        Assert.Equal(1, shown);

        tray.OnStopRecording!.Invoke();
        await Wait.UntilAsync(() => vm.State == RecordingState.Completed, what: "tray stop");
        Assert.False(tray.IsVisible);

        await StartAndWaitForRecordingAsync(h);
        tray.OnQuit!.Invoke();
        await Wait.UntilAsync(() => vm.HasQuitConfirmation, what: "quit confirmation");
        Assert.Equal(0, quit);
        await vm.ConfirmQuitCommand.ExecuteAsync(null);
        await Wait.UntilAsync(() => quit == 1, what: "quit");
        Assert.Equal(RecordingState.Completed, vm.State);
        Assert.False(tray.IsVisible);
        Assert.NotNull(vm.LastResult);
    }

    [Fact]
    public async Task Tray_Unavailable_ExplainsWhyWindowCannotHideWhileRecording()
    {
        var tray = new FakeTrayIndicator { IsAvailable = false };
        await using var h = new VmHarness(settings: new InMemorySettingsService(BaseSettings()), tray: tray);
        MainWindowViewModel vm = h.ViewModel;
        Assert.False(vm.CanHideWindowWhileRecording);

        await StartAndWaitForRecordingAsync(h);
        Assert.True(vm.HasTrayUnavailableMessage);
        Assert.False(tray.IsVisible);
        Assert.False(vm.CanHideWindowWhileRecording);

        await StopAndWaitAsync(h);
        Assert.False(vm.HasTrayUnavailableMessage);
    }

    [Fact]
    public async Task Tray_TransientShowFailure_IsRetriedOnNextUpdateAndMessageClears()
    {
        var tray = new FakeTrayIndicator { FailShow = true };
        await using var h = new VmHarness(settings: new InMemorySettingsService(BaseSettings()), tray: tray);
        MainWindowViewModel vm = h.ViewModel;

        await StartAndWaitForRecordingAsync(h);
        Assert.True(vm.HasTrayUnavailableMessage);
        Assert.False(tray.IsVisible);
        Assert.Equal(0, tray.ShowCount);

        tray.FailShow = false;
        await vm.PauseCommand.ExecuteAsync(null);
        Assert.False(vm.HasTrayUnavailableMessage);
        Assert.True(tray.IsVisible);
        Assert.Equal(1, tray.ShowCount);
        Assert.True(vm.CanHideWindowWhileRecording);

        await StopAndWaitAsync(h);
        Assert.False(tray.IsVisible);
    }

    // UI milestone 2: crash repair and resilience messages

    [Fact]
    public async Task CrashRepair_InitializeDetectsAndRepairs_AndOffersConversionForOpus()
    {
        await using var h = new VmHarness(settings: new InMemorySettingsService(BaseSettings()));
        MainWindowViewModel vm = h.ViewModel;
        string baseName = "2026-12-17_10-00-00_system";
        string tempFile = "." + baseName + ".system.track.wav.part";
        var writer = new WavWriter(Path.Combine(h.Folder.Path, tempFile));
        writer.WriteFrames(new float[24_000 * 2], 24_000);
        await writer.DisposeAsync();
        var manifest = new TezaSoe.SystemAudioRecording.Core.Recovery.RecordingManifest
        {
            Id = "recover-me",
            StartedAt = DateTimeOffset.Now,
            SaveFolder = h.Folder.Path,
            BaseName = baseName,
            OutputMode = OutputMode.Separate,
            Format = RecordingFormat.Opus,
            BitrateKbps = 96,
            Tracks =
            [
                new TezaSoe.SystemAudioRecording.Core.Recovery.TrackManifest
                {
                    SourceKey = "system",
                    Kind = RecordingSourceKind.System,
                    DisplayName = "System",
                    TempFileName = tempFile,
                },
            ],
        };
        new TezaSoe.SystemAudioRecording.Core.Recovery.PendingRecordingStore(h.Folder.Path).Save(manifest);

        await vm.InitializeAsync();
        Assert.True(vm.HasCrashRepairPrompt);
        Assert.NotNull(vm.CrashRepairMessage);
        Assert.True(vm.RecoverPendingCommand.CanExecute(null));

        await vm.RecoverPendingCommand.ExecuteAsync(null);
        Assert.False(vm.HasCrashRepairPrompt);
        Assert.Null(vm.ResilienceMessage);
        Assert.True(vm.HasResult);
        Assert.StartsWith($"Recovered 1 file to {h.Folder.Path}:", vm.ResultMessage);
        Assert.True(vm.HasRecoveryConversionOffer);
        Assert.Contains("Opus", vm.RecoveryConversionOfferMessage);
        Assert.Contains("96", vm.RecoveryConversionOfferMessage);
        string wav = Assert.Single(Directory.GetFiles(h.Folder.Path, "*.wav"));
        Assert.Contains(vm.Recordings, r => r.Path == wav);

        vm.AcceptRecoveryConversionCommand.Execute(null);
        Assert.True(vm.IsConverterPage);
        Assert.False(vm.HasRecoveryConversionOffer);
        Assert.Equal(RecordingFormat.Opus, vm.Converter.SelectedTargetFormat!.Value);
        Assert.Equal(96, vm.Converter.SelectedBitrate!.Value);
        ConversionItemViewModel item = Assert.Single(vm.Converter.Items);
        Assert.Equal(wav, item.SourcePath);
    }

    [Fact]
    public async Task Resilience_LowDiskWarnsThenStopsCleanly_AndMessageSurvivesStop()
    {
        var disk = new FakeDiskSpaceProvider();
        await using var h = new VmHarness(
            settings: new InMemorySettingsService(BaseSettings()),
            diskSpace: disk,
            lowDiskWarnBytes: 200L * 1024 * 1024,
            lowDiskStopBytes: 20L * 1024 * 1024,
            diskCheckInterval: TimeSpan.FromMilliseconds(40));
        MainWindowViewModel vm = h.ViewModel;

        await StartAndWaitForRecordingAsync(h);
        await Task.Delay(100);
        Assert.Null(vm.WarningMessage);
        disk.AvailableBytes = 150L * 1024 * 1024;
        await Wait.UntilAsync(
            () => vm.WarningMessage?.Contains("Disk space is low", StringComparison.OrdinalIgnoreCase) == true,
            3000,
            $"low-disk warning (state={vm.State}, warning={vm.WarningMessage}, resilience={vm.ResilienceMessage}, error={vm.ErrorMessage}, result={vm.LastResult?.Message})");
        Assert.Equal(RecordingState.Recording, vm.State);
        Assert.Null(vm.ResilienceMessage);

        disk.AvailableBytes = 5L * 1024 * 1024;
        await Wait.UntilAsync(() => vm.State == RecordingState.Completed, what: "low-disk stop");

        Assert.NotNull(vm.ResilienceMessage);
        Assert.Contains("disk space is low", vm.ResilienceMessage, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("kept", vm.ResilienceMessage, StringComparison.OrdinalIgnoreCase);
        Assert.NotNull(vm.LastResult);
        Assert.Contains(vm.LastResult!.OutputPaths, p => File.Exists(p));
    }

    [Fact]
    public async Task Resilience_EarlyDiskWarningMentioningStoppedSafely_IsNotPromotedAsDiskStop()
    {
        await using var h = new VmHarness(settings: new InMemorySettingsService(BaseSettings()));
        MainWindowViewModel vm = h.ViewModel;
        await StartAndWaitForRecordingAsync(h);
        FakeAudioSource system = h.Backend.CreatedSources.First(s => s.Kind == RecordingSourceKind.System);

        system.SimulateFault(
            FaultKind.DiskSpace,
            "Disk space is low: the recording will be stopped safely once the disk is full.",
            terminal: false);
        await Wait.UntilAsync(() => vm.WarningMessage?.Contains("Disk space is low") == true, what: "disk warning");

        system.SimulateFault(FaultKind.Other, "Recording ended.", terminal: true);
        await Wait.UntilAsync(() => vm.State is RecordingState.Completed or RecordingState.Faulted, what: "recording end");

        Assert.Null(vm.ResilienceMessage);
    }

    [Fact]
    public async Task Resilience_DiskStopKindWithoutStopWording_BecomesPersistent()
    {
        await using var h = new VmHarness(settings: new InMemorySettingsService(BaseSettings()));
        MainWindowViewModel vm = h.ViewModel;
        await StartAndWaitForRecordingAsync(h);
        FakeAudioSource system = h.Backend.CreatedSources.First(s => s.Kind == RecordingSourceKind.System);

        system.SimulateFault(
            FaultKind.DiskSpaceStop,
            "Disk space ran out; the recording was finalized and kept.",
            terminal: false);
        await Wait.UntilAsync(() => vm.WarningMessage?.Contains("Disk space ran out") == true, what: "disk stop warning");

        system.SimulateFault(FaultKind.Other, "Recording ended.", terminal: true);
        await Wait.UntilAsync(() => vm.State is RecordingState.Completed or RecordingState.Faulted, what: "recording end");

        Assert.NotNull(vm.ResilienceMessage);
        Assert.Contains("Disk space ran out", vm.ResilienceMessage);
    }

    [Fact]
    public async Task Resilience_DeviceChangeAndAppExit_ShowPersistentMessages_AndAppExitKeepsFile()
    {
        await using var h = new VmHarness(settings: new InMemorySettingsService(BaseSettings()));
        MainWindowViewModel vm = h.ViewModel;

        await StartAndWaitForRecordingAsync(h);
        FakeAudioSource system = h.Backend.CreatedSources.First(s => s.Kind == RecordingSourceKind.System);
        system.SimulateFault(FaultKind.DeviceChanged, "The output device changed. Recording continues on the new device.", terminal: false);
        await Wait.UntilAsync(() => vm.ResilienceMessage?.Contains("device changed", StringComparison.OrdinalIgnoreCase) == true, what: "device change message");
        Assert.Equal(RecordingState.Recording, vm.State);

        system.SimulateFault(FaultKind.AppExited, "The chosen app exited. The recording was stopped cleanly and the file was kept.", terminal: true);
        await Wait.UntilAsync(() => vm.State == RecordingState.Completed, what: "app exit stop");
        Assert.Contains("exited", vm.ResilienceMessage, StringComparison.OrdinalIgnoreCase);
        Assert.NotNull(vm.LastResult);
        Assert.Contains(vm.LastResult!.OutputPaths, p => File.Exists(p));
    }

    [Fact]
    public async Task Resilience_DeviceRecovery_ClearsDialog_AndOutageWarningDoesNotDependOnText()
    {
        await using var h = new VmHarness(settings: new InMemorySettingsService(BaseSettings()));
        MainWindowViewModel vm = h.ViewModel;

        await StartAndWaitForRecordingAsync(h);
        FakeAudioSource system = h.Backend.CreatedSources.First(s => s.Kind == RecordingSourceKind.System);
        system.SimulateFault(FaultKind.DeviceChanged, "Output switched. Attempting to reconnect.", terminal: false);
        await Wait.UntilAsync(() => vm.ResilienceMessage is not null, what: "device outage dialog");
        Assert.Contains("Attempting to reconnect", vm.ResilienceMessage);

        system.SimulateFault(FaultKind.DeviceChanged, "The output device is back.", terminal: false, isRecovery: true);
        await Wait.UntilAsync(() => vm.ResilienceMessage is null, what: "recovery clears the dialog");
        Assert.Contains("output device is back", vm.NoticeMessage);
        Assert.Null(vm.WarningMessage);
        Assert.Equal(RecordingState.Recording, vm.State);
        await StopAndWaitAsync(h);
    }

    [Fact]
    public async Task Resilience_RecoveryOnlyClearsItsOwnSourceOutage()
    {
        await using var h = new VmHarness(settings: new InMemorySettingsService(BaseSettings()));
        MainWindowViewModel vm = h.ViewModel;

        await StartAndWaitForRecordingAsync(h);
        FakeAudioSource system = h.Backend.CreatedSources.First(s => s.Kind == RecordingSourceKind.System);
        FakeAudioSource microphone = h.Backend.CreatedSources.First(s => s.Kind == RecordingSourceKind.Microphone);
        system.SimulateFault(FaultKind.DeviceChanged, "System audio is reconnecting.", terminal: false);
        microphone.SimulateFault(FaultKind.DeviceChanged, "Microphone is reconnecting.", terminal: false);
        await Wait.UntilAsync(
            () => vm.ResilienceMessage?.Contains("System audio is reconnecting") == true
                && vm.ResilienceMessage.Contains("Microphone is reconnecting"),
            what: "both outages shown");

        microphone.SimulateFault(FaultKind.DeviceChanged, "The microphone in use is now \"MacBook Microphone\".", terminal: false, isRecovery: true);
        await Wait.UntilAsync(() => vm.NoticeMessage?.Contains("MacBook Microphone") == true, what: "microphone recovery notice");
        Assert.Contains("System audio is reconnecting", vm.ResilienceMessage ?? string.Empty);
        Assert.DoesNotContain("Microphone is reconnecting", vm.ResilienceMessage ?? string.Empty);

        system.SimulateFault(FaultKind.DeviceChanged, "System audio is back.", terminal: false, isRecovery: true);
        await Wait.UntilAsync(() => vm.ResilienceMessage is null, what: "system recovery clears remaining outage");
        await StopAndWaitAsync(h);
    }

    [Fact]
    public async Task Resilience_PauseClearsLiveOutageNotices()
    {
        await using var h = new VmHarness(settings: new InMemorySettingsService(BaseSettings()));
        MainWindowViewModel vm = h.ViewModel;

        await StartAndWaitForRecordingAsync(h);
        FakeAudioSource system = h.Backend.CreatedSources.First(s => s.Kind == RecordingSourceKind.System);
        system.SimulateFault(FaultKind.DeviceChanged, "System audio is reconnecting.", terminal: false);
        await Wait.UntilAsync(() => vm.ResilienceMessage?.Contains("System audio is reconnecting") == true, what: "system outage");

        await vm.PauseCommand.ExecuteAsync(null);
        await Wait.UntilAsync(() => vm.IsPaused, what: "pause");
        Assert.Null(vm.ResilienceMessage);

        await vm.ResumeCommand.ExecuteAsync(null);
        await Wait.UntilAsync(() => vm.State == RecordingState.Recording, what: "resume");
        Assert.Null(vm.ResilienceMessage);

        await StopAndWaitAsync(h);
    }

    private static async Task<VmHarness> SilentHarnessAsync(bool microphoneEnabled, OutputDeviceKind outputKind)
    {
        AppSettings settings = BaseSettings();
        settings.MicrophoneEnabled = microphoneEnabled;
        var h = new VmHarness(
            backend: new FakeAudioCaptureBackend(new FakeBackendOptions(Silent: true)),
            settings: new InMemorySettingsService(settings),
            silenceSeconds: 0.2);
        h.Probe.Device = new OutputDeviceInfo("Test Output", outputKind);
        await h.ViewModel.InitializeAsync();
        return h;
    }

    [Fact]
    public async Task SilenceOffer_NoSystemSource_NotOfferedForSilentMicrophone()
    {
        AppSettings settings = BaseSettings();
        settings.MicrophoneEnabled = true;
        await using var h = new VmHarness(
            backend: new FakeAudioCaptureBackend(new FakeBackendOptions(MicrophoneSilent: true)),
            settings: new InMemorySettingsService(settings),
            silenceSeconds: 0.2);
        h.Probe.Device = new OutputDeviceInfo("Test Output", OutputDeviceKind.Speakers);
        MainWindowViewModel vm = h.ViewModel;
        await vm.InitializeAsync();
        vm.IsScopeNoneSelected = true;

        await StartAndWaitForRecordingAsync(h);
        await Wait.UntilAsync(() => vm.WarningMessage is not null, what: "microphone silence warning");

        Assert.False(vm.ShowSwitchToMicrophoneOffer);
        Assert.False(vm.CanOfferSwitchToMicrophone);
        await StopAndWaitAsync(h);
    }

    [Fact]
    public async Task SilenceOffer_SystemAudioWithSoundAndSilentMicrophone_NotOffered()
    {
        AppSettings settings = BaseSettings();
        settings.MicrophoneEnabled = true;
        await using var h = new VmHarness(
            backend: new FakeAudioCaptureBackend(new FakeBackendOptions(MicrophoneSilent: true)),
            settings: new InMemorySettingsService(settings),
            silenceSeconds: 0.2);
        h.Probe.Device = new OutputDeviceInfo("Test Output", OutputDeviceKind.Speakers);
        MainWindowViewModel vm = h.ViewModel;
        await vm.InitializeAsync();

        await StartAndWaitForRecordingAsync(h);
        await Wait.UntilAsync(() => vm.WarningMessage is not null, what: "microphone silence warning");
        await Wait.UntilAsync(
            () => vm.Tracks.Any(t => t.Key == "system" && t.Level > 0),
            what: "system audio level");

        Assert.False(vm.ShowSwitchToMicrophoneOffer);
        Assert.False(vm.CanOfferSwitchToMicrophone);
        await StopAndWaitAsync(h);
    }

    [Fact]
    public async Task SilenceOffer_WholeSystemWithoutMicrophone_IsOfferedOnSpeakers()
    {
        await using VmHarness h = await SilentHarnessAsync(microphoneEnabled: false, OutputDeviceKind.Speakers);
        MainWindowViewModel vm = h.ViewModel;

        await StartAndWaitForRecordingAsync(h);
        await Wait.UntilAsync(() => vm.WarningMessage is not null, what: "silence warning");
        await Wait.UntilAsync(() => vm.CanOfferSwitchToMicrophone, what: "switch offer");

        Assert.True(vm.ShowSwitchToMicrophoneOffer);
        Assert.True(vm.CanOfferSwitchToMicrophone);
        await StopAndWaitAsync(h);
    }

    [Fact]
    public async Task StartFailure_BecauseOfMicrophone_DoesNotOfferMicrophoneMode()
    {
        await using var h = new VmHarness(settings: new InMemorySettingsService(BaseSettings()));
        h.Probe.Device = new OutputDeviceInfo("Test Output", OutputDeviceKind.Speakers);
        MainWindowViewModel vm = h.ViewModel;
        h.Backend.NextCreateFailure = new CaptureUnavailableException("Microphone capture is unavailable right now.");
        h.Backend.NextCreateFailureForKind = RecordingSourceKind.Microphone;

        await vm.StartCommand.ExecuteAsync(null);

        Assert.True(vm.HasError);
        Assert.False(vm.ShowSwitchToMicrophoneOffer);
        Assert.False(vm.CanOfferSwitchToMicrophone);
    }

    [Fact]
    public async Task StartFailure_OnHeadphones_DoesNotOfferMicrophoneMode()
    {
        await using var h = new VmHarness(settings: new InMemorySettingsService(BaseSettings()));
        h.Probe.Device = new OutputDeviceInfo("Test Headphones", OutputDeviceKind.Headphones);
        MainWindowViewModel vm = h.ViewModel;
        h.Backend.NextCreateFailure = new CaptureUnavailableException("System audio recording permission was denied.");

        await vm.StartCommand.ExecuteAsync(null);

        Assert.True(vm.HasError);
        Assert.False(vm.ShowSwitchToMicrophoneOffer);
        Assert.False(vm.CanOfferSwitchToMicrophone);
    }

    [Fact]
    public async Task SilenceOffer_Headphones_NeverOffered_EvenForApplicationScope()
    {
        await using VmHarness h = await SilentHarnessAsync(microphoneEnabled: true, OutputDeviceKind.Headphones);
        MainWindowViewModel vm = h.ViewModel;
        vm.IsScopeApplicationSelected = true;
        await Wait.UntilAsync(() => !vm.IsLoadingApps && vm.Apps.Count > 0, what: "app list");
        vm.SelectedApp = vm.Apps.First();

        await StartAndWaitForRecordingAsync(h);
        await Wait.UntilAsync(() => vm.WarningMessage is not null, what: "silence warning");

        Assert.False(vm.CanOfferSwitchToMicrophone);
        await StopAndWaitAsync(h);
    }

    [Fact]
    public async Task SilenceOffer_Speakers_OfferedForApplicationScopeAndMicrophoneTrack()
    {
        await using (VmHarness h = await SilentHarnessAsync(microphoneEnabled: false, OutputDeviceKind.Speakers))
        {
            MainWindowViewModel vm = h.ViewModel;
            vm.IsScopeApplicationSelected = true;
            await Wait.UntilAsync(() => !vm.IsLoadingApps && vm.Apps.Count > 0, what: "app list");
            vm.SelectedApp = vm.Apps.First();
            await StartAndWaitForRecordingAsync(h);
            await Wait.UntilAsync(() => vm.WarningMessage is not null, what: "silence warning");
            await Wait.UntilAsync(() => vm.CanOfferSwitchToMicrophone, what: "switch offer");
            Assert.True(vm.CanOfferSwitchToMicrophone);
            await StopAndWaitAsync(h);
        }

        await using (VmHarness h = await SilentHarnessAsync(microphoneEnabled: true, OutputDeviceKind.Speakers))
        {
            MainWindowViewModel vm = h.ViewModel;
            await StartAndWaitForRecordingAsync(h);
            await Wait.UntilAsync(() => vm.WarningMessage is not null, what: "silence warning");
            await Wait.UntilAsync(() => vm.CanOfferSwitchToMicrophone, what: "switch offer");
            Assert.True(vm.CanOfferSwitchToMicrophone);
            await StopAndWaitAsync(h);
        }
    }

    [Fact]
    public async Task CompletionState_IsNotPublishedBeforeResultIsApplied()
    {
        await using var h = new VmHarness(settings: new InMemorySettingsService(BaseSettings()));
        MainWindowViewModel vm = h.ViewModel;
        bool completedPublishedDuringEngineStateChange = false;
        h.Engine.StateChanged += state =>
        {
            if (state == RecordingState.Completed)
                completedPublishedDuringEngineStateChange = vm.State == RecordingState.Completed;
        };

        await StartAndWaitForRecordingAsync(h);
        await StopAndWaitAsync(h);

        Assert.False(completedPublishedDuringEngineStateChange,
            "The view model published Completed while the engine was still raising StateChanged, before the result was applied.");
        Assert.Equal(RecordingState.Completed, vm.State);
        Assert.NotNull(vm.LastResult);
        Assert.False(string.IsNullOrWhiteSpace(vm.ResultMessage));
    }

    private static string WriteWav(string folder, string fileName, int seconds = 1, int sampleRate = 48_000, int channels = 1)
    {
        string path = Path.Combine(folder, fileName);
        int dataBytes = sampleRate * channels * 2 * seconds;
        using FileStream stream = File.Create(path);
        using var writer = new BinaryWriter(stream);
        writer.Write("RIFF"u8);
        writer.Write(36 + dataBytes);
        writer.Write("WAVE"u8);
        writer.Write("fmt "u8);
        writer.Write(16);
        writer.Write((short)1);
        writer.Write((short)channels);
        writer.Write(sampleRate);
        writer.Write(sampleRate * channels * 2);
        writer.Write((short)(channels * 2));
        writer.Write((short)16);
        writer.Write("data"u8);
        writer.Write(dataBytes);
        writer.Write(new byte[dataBytes]);
        return path;
    }

    // Mac v1 fix item 5: crash repair runs only once at startup and never offers the recording in progress

    private static void SaveCrashedRecording(string folder, string id)
    {
        string baseName = "2026-12-17_10-00-00_system";
        string tempFile = "." + baseName + ".system.track.wav.part";
        var writer = new WavWriter(Path.Combine(folder, tempFile));
        writer.WriteFrames(new float[24_000 * 2], 24_000);
        writer.DisposeAsync().AsTask().GetAwaiter().GetResult();
        var manifest = new TezaSoe.SystemAudioRecording.Core.Recovery.RecordingManifest
        {
            Id = id,
            StartedAt = DateTimeOffset.Now,
            SaveFolder = folder,
            BaseName = baseName,
            OutputMode = OutputMode.Separate,
            Format = RecordingFormat.Wav,
            BitrateKbps = 96,
            Tracks =
            [
                new TezaSoe.SystemAudioRecording.Core.Recovery.TrackManifest
                {
                    SourceKey = "system",
                    Kind = RecordingSourceKind.System,
                    DisplayName = "System",
                    TempFileName = tempFile,
                },
            ],
        };
        new TezaSoe.SystemAudioRecording.Core.Recovery.PendingRecordingStore(folder).Save(manifest);
    }

    [Fact]
    public async Task CrashRepair_PromptIsOfferedOnlyOnceAtStartup_NotAgainWhenWindowShows()
    {
        await using var h = new VmHarness(settings: new InMemorySettingsService(BaseSettings()));
        MainWindowViewModel vm = h.ViewModel;
        SaveCrashedRecording(h.Folder.Path, "recover-me");

        await vm.InitializeAsync();
        Assert.True(vm.HasCrashRepairPrompt);
        vm.DismissCrashRepairCommand.Execute(null);
        Assert.False(vm.HasCrashRepairPrompt);

        // Tray "Show window" can re-fire the window's startup hook; the prompt must not come back.
        await vm.InitializeAsync();
        Assert.False(vm.HasCrashRepairPrompt);
    }

    [Fact]
    public async Task CrashRepair_UnrecoverableManifest_IsDismissedForGood()
    {
        await using var h = new VmHarness(settings: new InMemorySettingsService(BaseSettings()));
        MainWindowViewModel vm = h.ViewModel;
        string baseName = "2026-12-17_11-00-00_lost";
        var manifest = new TezaSoe.SystemAudioRecording.Core.Recovery.RecordingManifest
        {
            Id = "unrecoverable",
            StartedAt = DateTimeOffset.Now,
            SaveFolder = h.Folder.Path,
            BaseName = baseName,
            OutputMode = OutputMode.Separate,
            Format = RecordingFormat.Wav,
            Tracks =
            [
                new TezaSoe.SystemAudioRecording.Core.Recovery.TrackManifest
                {
                    SourceKey = "system",
                    Kind = RecordingSourceKind.System,
                    DisplayName = "System",
                    TempFileName = "." + baseName + ".system.track.wav.part",
                    FinalPath = Path.Combine(h.Folder.Path, baseName + "_system.wav"),
                },
            ],
        };
        var store = new TezaSoe.SystemAudioRecording.Core.Recovery.PendingRecordingStore(h.Folder.Path);
        store.Save(manifest);

        await vm.InitializeAsync();
        Assert.True(vm.HasCrashRepairPrompt);
        await vm.RecoverPendingCommand.ExecuteAsync(null);

        Assert.True(vm.HasCrashRepairPrompt);
        Assert.Contains("Nothing could be recovered", vm.CrashRepairMessage);
        Assert.Contains("Dismiss", vm.CrashRepairMessage);
        Assert.Single(store.LoadAll());

        vm.DismissCrashRepairCommand.Execute(null);
        Assert.False(vm.HasCrashRepairPrompt);
        Assert.Empty(store.LoadAll());
        Assert.True(File.Exists(Path.Combine(store.Folder, "unrecoverable.json.dismissed")) || Directory.GetFiles(store.Folder, "*.dismissed").Length == 1);
    }

    [Fact]
    public async Task CrashRepair_NeverOffersTheRecordingInProgress()
    {
        await using var h = new VmHarness(settings: new InMemorySettingsService(BaseSettings()));
        MainWindowViewModel vm = h.ViewModel;

        await StartAndWaitForRecordingAsync(h);
        var pending = new TezaSoe.SystemAudioRecording.Core.Recovery.PendingRecordingStore(h.Folder.Path).LoadAll();
        Assert.Single(pending);

        await vm.InitializeAsync();
        Assert.False(vm.HasCrashRepairPrompt);
        Assert.Null(vm.CrashRepairMessage);

        await StopAndWaitAsync(h);
    }

    [Fact]
    public async Task CrashRepair_RepairLeavesTheRecordingInProgressAlone()
    {
        await using var h = new VmHarness(settings: new InMemorySettingsService(BaseSettings()));
        MainWindowViewModel vm = h.ViewModel;
        SaveCrashedRecording(h.Folder.Path, "crashed-before");

        await vm.InitializeAsync();
        Assert.True(vm.HasCrashRepairPrompt);

        await StartAndWaitForRecordingAsync(h);
        string activeManifestId = Assert.Single(
            new TezaSoe.SystemAudioRecording.Core.Recovery.PendingRecordingStore(h.Folder.Path).LoadAll(),
            p => p.Manifest.Id != "crashed-before").Manifest.Id;

        await vm.RecoverPendingCommand.ExecuteAsync(null);

        var remaining = new TezaSoe.SystemAudioRecording.Core.Recovery.PendingRecordingStore(h.Folder.Path).LoadAll();
        Assert.Contains(remaining, p => p.Manifest.Id == activeManifestId);
        Assert.DoesNotContain(remaining, p => p.Manifest.Id == "crashed-before");
        Assert.Equal(RecordingState.Recording, vm.State);
        Assert.Null(vm.ResilienceMessage);
        Assert.True(vm.HasResult);
        Assert.StartsWith($"Recovered 1 file to {h.Folder.Path}:", vm.ResultMessage);
        Assert.DoesNotContain("Some steps reported", vm.ResultMessage);

        await StopAndWaitAsync(h);
    }

    // Mac v1 fix item 6: quitting during a recording asks "Stop and save" / "Cancel"

    [Fact]
    public async Task Quit_DuringRecording_AsksToStopAndSaveOrCancel_AndCancelKeepsRecording()
    {
        await using var h = new VmHarness(settings: new InMemorySettingsService(BaseSettings()));
        MainWindowViewModel vm = h.ViewModel;
        await StartAndWaitForRecordingAsync(h);
        int quit = 0;
        int shown = 0;
        vm.QuitRequested += () => quit++;
        vm.ShowMainWindowRequested += () => shown++;

        await vm.RequestQuitAsync();
        Assert.Equal(0, quit);
        Assert.True(vm.HasQuitConfirmation);
        Assert.Equal(1, shown);
        Assert.Equal(RecordingState.Recording, vm.State);

        vm.CancelQuitCommand.Execute(null);
        Assert.False(vm.HasQuitConfirmation);
        Assert.Equal(0, quit);
        Assert.Equal(RecordingState.Recording, vm.State);

        await vm.RequestQuitAsync();
        Assert.True(vm.HasQuitConfirmation);
        await vm.ConfirmQuitCommand.ExecuteAsync(null);
        await Wait.UntilAsync(() => quit == 1, what: "quit after stop and save");
        Assert.False(vm.HasQuitConfirmation);
        Assert.Equal(RecordingState.Completed, vm.State);
    }

    [Fact]
    public async Task Quit_StopAndSave_FinishesLikeStop_WithMp3Conversion()
    {
        AppSettings settings = BaseSettings();
        settings.Format = RecordingFormat.Mp3;
        settings.Mp3BitrateKbps = 192;
        await using var h = new VmHarness(settings: new InMemorySettingsService(settings));
        MainWindowViewModel vm = h.ViewModel;
        await StartAndWaitForRecordingAsync(h);
        await Task.Delay(400);
        int quit = 0;
        vm.QuitRequested += () => quit++;

        await vm.RequestQuitAsync();
        Assert.True(vm.HasQuitConfirmation);
        Assert.Equal(0, quit);

        await vm.ConfirmQuitCommand.ExecuteAsync(null);
        await Wait.UntilAsync(() => quit == 1, what: "quit after stop and save");

        Assert.NotNull(vm.LastResult);
        Assert.True(vm.LastResult!.Succeeded, vm.LastResult.Error?.Message ?? vm.LastResult.Message);
        Assert.Contains(vm.LastResult.OutputPaths, p => p.EndsWith(".mp3", StringComparison.OrdinalIgnoreCase));
        Assert.All(vm.LastResult.OutputPaths, p => Assert.True(File.Exists(p)));
        Assert.Equal(RecordingState.Completed, vm.State);
    }

    [Fact]
    public async Task Quit_WhenNotRecording_QuitsImmediatelyWithoutPrompt()
    {
        await using var h = new VmHarness(settings: new InMemorySettingsService(BaseSettings()));
        MainWindowViewModel vm = h.ViewModel;
        int quit = 0;
        vm.QuitRequested += () => quit++;
        await vm.RequestQuitAsync();
        Assert.Equal(1, quit);
        Assert.False(vm.HasQuitConfirmation);
    }

    [Fact]
    public async Task ChangingSelectedApp_UpdatesOutputSummaryImmediately()
    {
        await using var h = new VmHarness(settings: new InMemorySettingsService(BaseSettings()));
        MainWindowViewModel vm = h.ViewModel;
        await vm.InitializeAsync();
        vm.IsScopeApplicationSelected = true;
        await Wait.UntilAsync(() => vm.Apps.Count == 2, what: "apps loaded");

        vm.SelectedApp = vm.Apps[0];
        string first = vm.OutputSummary;
        vm.SelectedApp = vm.Apps[1];
        string second = vm.OutputSummary;

        Assert.Contains("Fake Player A", first);
        Assert.Contains("Fake Player B", second);
        Assert.NotEqual(first, second);
    }

    [Fact]
    public async Task SwitchingToMicrophoneMode_SelectsMixedTrackAndShowsNotice()
    {
        await using var h = new VmHarness(settings: new InMemorySettingsService(BaseSettings()));
        MainWindowViewModel vm = h.ViewModel;
        await vm.InitializeAsync();

        vm.IsMicrophoneModeSelected = true;

        Assert.NotNull(vm.SelectedOutputModeChoice);
        Assert.Equal(OutputMode.Mixed, vm.SelectedOutputModeChoice!.Value);
        Assert.Contains("Mixed track", vm.SelectedOutputModeChoice.Label);
        Assert.Contains("headphones", vm.MicrophoneModeNotice, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("room noise", vm.MicrophoneModeNotice, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("Microphone (acoustic)", vm.OutputSummary);
    }

    [Fact]
    public async Task Stop_ResetsTrackMeters_AndOldTracksDoNotRemain()
    {
        await using var h = new VmHarness(settings: new InMemorySettingsService(BaseSettings()));
        MainWindowViewModel vm = h.ViewModel;
        await vm.InitializeAsync();
        await StartAndWaitForRecordingAsync(h);
        await Wait.UntilAsync(() => vm.Tracks.Count == 2 && vm.Tracks.All(t => t.Level > 0), what: "two live tracks");

        await StopAndWaitAsync(h);

        Assert.False(vm.IsActive);
        Assert.Empty(vm.Tracks);
        Assert.All(vm.Tracks, t => Assert.Equal(0, t.Level));
    }

    [Fact]
    public async Task FormatChoices_ShowApproximateSizePerHour()
    {
        await using var h = new VmHarness(settings: new InMemorySettingsService(BaseSettings()));
        MainWindowViewModel vm = h.ViewModel;
        await vm.InitializeAsync();

        Assert.Equal("WAV (lossless) — ~691 MB per hour per file", vm.FormatOptions.Single(c => c.Value == RecordingFormat.Wav).Label);
        Assert.Equal("MP3 — ~86 MB per hour per file at 192 kbps", vm.FormatOptions.Single(c => c.Value == RecordingFormat.Mp3).Label);
        Assert.Equal("Opus — ~43 MB per hour per file at 96 kbps", vm.FormatOptions.Single(c => c.Value == RecordingFormat.Opus).Label);

        vm.SelectedFormatChoice = vm.FormatOptions.First(c => c.Value == RecordingFormat.Mp3);
        Assert.Equal("128 kbps — ~58 MB per hour per file", vm.BitrateChoices.Single(c => c.Value == 128).Label);
        Assert.Equal("192 kbps — ~86 MB per hour per file", vm.BitrateChoices.Single(c => c.Value == 192).Label);
        Assert.Equal("320 kbps — ~144 MB per hour per file", vm.BitrateChoices.Single(c => c.Value == 320).Label);
        vm.SelectedBitrateChoice = vm.BitrateChoices.Single(c => c.Value == 192);
        Assert.Equal("MP3 — ~86 MB per hour per file at 192 kbps", vm.FormatOptions.Single(c => c.Value == RecordingFormat.Mp3).Label);

        vm.SelectedFormatChoice = vm.FormatOptions.First(c => c.Value == RecordingFormat.Opus);
        Assert.Equal("64 kbps — ~29 MB per hour per file", vm.BitrateChoices.Single(c => c.Value == 64).Label);
        Assert.Equal("96 kbps — ~43 MB per hour per file", vm.BitrateChoices.Single(c => c.Value == 96).Label);
        vm.SelectedBitrateChoice = vm.BitrateChoices.Single(c => c.Value == 192);
        Assert.Equal("Opus — ~86 MB per hour per file at 192 kbps", vm.FormatOptions.Single(c => c.Value == RecordingFormat.Opus).Label);
    }

    [Fact]
    public async Task FormatSizeHint_UsesApproximateBytesPerHourAndCountsEveryOutputFile()
    {
        AppSettings settings = BaseSettings();
        settings.Format = RecordingFormat.Wav;
        settings.OutputMode = OutputMode.Separate;
        settings.MicrophoneEnabled = true;
        await using var h = new VmHarness(settings: new InMemorySettingsService(settings));
        MainWindowViewModel vm = h.ViewModel;
        await vm.InitializeAsync();

        // Whole system + microphone, separate tracks: two files.
        Assert.Equal("About 1382 MB per hour for 2 files at 48 kHz, 16-bit stereo (WAV).", vm.FormatSizeHint);

        vm.SelectedOutputModeChoice = vm.OutputModes.First(c => c.Value == OutputMode.Both);
        Assert.Equal("About 2074 MB per hour for 3 files at 48 kHz, 16-bit stereo (WAV).", vm.FormatSizeHint);

        vm.SelectedFormatChoice = vm.FormatOptions.First(c => c.Value == RecordingFormat.Mp3);
        vm.SelectedBitrateChoice = vm.BitrateChoices.First(c => c.Value == 192);
        // 86 MB per file at 192 kbps, three files (two tracks and the mix).
        Assert.Equal("About 259 MB per hour for 3 files at 192 kbps (MP3).", vm.FormatSizeHint);

        vm.SelectedOutputModeChoice = vm.OutputModes.First(c => c.Value == OutputMode.Mixed);
        Assert.Equal("About 86 MB per hour at 192 kbps (MP3).", vm.FormatSizeHint);

        vm.SelectedFormatChoice = vm.FormatOptions.First(c => c.Value == RecordingFormat.Wav);
        Assert.Equal("About 691 MB per hour at 48 kHz, 16-bit stereo (WAV).", vm.FormatSizeHint);
    }

    [Fact]
    public async Task SaveFolder_TrimsTrailingSlashInDisplay()
    {
        AppSettings settings = BaseSettings();
        settings.SaveFolder = h_FolderWithSlash();
        await using var h = new VmHarness(settings: new InMemorySettingsService(settings));
        MainWindowViewModel vm = h.ViewModel;
        await vm.InitializeAsync();

        Assert.DoesNotContain("//", vm.SaveFolderLabel);
        Assert.False(vm.SaveFolder.EndsWith('/'));
        Assert.False(vm.SaveFolder.EndsWith('\\'));

        static string h_FolderWithSlash() => Path.Combine(Path.GetTempPath(), "sar-folder").TrimEnd('/') + "/";
    }

    [Fact]
    public async Task Discard_RequiresConfirmation_ThenStopsAndDeletesFiles()
    {
        await using var h = new VmHarness(settings: new InMemorySettingsService(BaseSettings()));
        MainWindowViewModel vm = h.ViewModel;
        await vm.InitializeAsync();
        await StartAndWaitForRecordingAsync(h);
        await Wait.UntilAsync(() => vm.Tracks.Count > 0 && vm.Tracks.All(t => t.Level > 0), what: "live tracks");

        vm.RequestDiscardCommand.Execute(null);
        Assert.True(vm.IsDiscardConfirmationVisible);
        Assert.True(vm.IsActive);
        Assert.NotEmpty(Directory.GetFiles(h.Folder.Path));

        vm.CancelDiscardCommand.Execute(null);
        Assert.False(vm.IsDiscardConfirmationVisible);
        Assert.True(vm.IsActive);

        vm.RequestDiscardCommand.Execute(null);
        await vm.ConfirmDiscardCommand.ExecuteAsync(null);

        Assert.False(vm.IsActive);
        Assert.Empty(Directory.GetFiles(h.Folder.Path, "*.wav"));
        Assert.Null(vm.LastResult);
        Assert.Contains("discarded", vm.ResultMessage, StringComparison.OrdinalIgnoreCase);
        Assert.Null(vm.ErrorMessage);
    }

    [Fact]
    public async Task Discard_WhileFlushHeld_StopsAndDeletesAllFiles()
    {
        using var entered = new ManualResetEventSlim(false);
        using var release = new ManualResetEventSlim(false);
        string? heldPath = null;
        try
        {
            await using var h = new VmHarness(
                settings: new InMemorySettingsService(BaseSettings()),
                firstFlushDelay: TimeSpan.FromMilliseconds(100),
                flushToDisk: target =>
                {
                    if (!target.Path.EndsWith(".part", StringComparison.Ordinal))
                        return;
                    heldPath = target.Path;
                    entered.Set();
                    release.Wait(TimeSpan.FromSeconds(5));
                });
            MainWindowViewModel vm = h.ViewModel;
            await vm.InitializeAsync();
            await StartAndWaitForRecordingAsync(h);
            Assert.True(entered.Wait(TimeSpan.FromSeconds(3)), "The first track flush did not start.");
            Assert.NotNull(heldPath);
            Assert.EndsWith(".part", heldPath, StringComparison.Ordinal);

            vm.RequestDiscardCommand.Execute(null);
            var stopWatch = Stopwatch.StartNew();
            await vm.ConfirmDiscardCommand.ExecuteAsync(null);
            stopWatch.Stop();

            Assert.False(vm.IsActive);
            Assert.True(stopWatch.Elapsed < TimeSpan.FromSeconds(2.0),
                $"Discard took {stopWatch.Elapsed.TotalSeconds:0.0} s while a flush was held.");
            Assert.Empty(Directory.GetFiles(h.Folder.Path, "*.wav"));
            Assert.Empty(Directory.GetFiles(h.Folder.Path, "*.part"));
            Assert.Null(vm.ErrorMessage);
            Assert.Contains("discarded", vm.ResultMessage, StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            release.Set();
        }
    }

    [Fact]
    public async Task AppsChanged_RefreshesAppList_DuringRecording_WithoutChangingRecordedSourceOrSavedSelection()
    {
        await using var h = new VmHarness(settings: new InMemorySettingsService(BaseSettings()));
        MainWindowViewModel vm = h.ViewModel;
        await vm.InitializeAsync();
        vm.IsScopeApplicationSelected = true;
        vm.MicrophoneEnabled = false;
        await Wait.UntilAsync(() => !vm.IsLoadingApps && vm.Apps.Count == 2, what: "initial app list");
        h.Backend.AppsOverride =
        [
            new AudioAppInfo("fake-c", "Video Call", "video-call", 201, true),
        ];

        h.Backend.RaiseAppsChanged();
        await Wait.UntilAsync(() => vm.Apps.Any(a => a.Name == "Video Call"), what: "app list refresh");
        vm.SelectedApp = vm.Apps.First(a => a.Id == "fake-c");
        await StartAndWaitForRecordingAsync(h);
        Assert.Equal("fake-c", h.Settings.Load().DefaultApplicationId);

        h.Backend.AppsOverride =
        [
            new AudioAppInfo("fake-d", "Music Player", "music-player", 202, true),
        ];
        h.Backend.RaiseAppsChanged();
        await Wait.UntilAsync(() => vm.Apps.Any(a => a.Name == "Music Player"), what: "app list refresh during recording");

        Assert.Contains("1 app is playing audio", vm.AppsStatus);
        Assert.True(vm.HasAppsStatus);
        Assert.Equal("fake-c", vm.SelectedApp?.Id);
        Assert.Equal("fake-c", h.Settings.Load().DefaultApplicationId);

        h.Backend.AppsOverride =
        [
            new AudioAppInfo("fake-d", "Music Player", "music-player", 202, true),
            new AudioAppInfo("fake-e", "Podcast", "podcast", 203, true),
        ];
        await StopAndWaitAsync(h);
        await Wait.UntilAsync(() => vm.Apps.Any(a => a.Name == "Podcast"), what: "app list refresh after recording");
        Assert.Equal("fake-c", h.Settings.Load().DefaultApplicationId);
    }

    [Fact]
    public async Task DevicesChanged_DuringRecording_RefreshesListsButKeepsRunningDevicesSelected()
    {
        var settings = new InMemorySettingsService(BaseSettings());
        await using var h = new VmHarness(settings: settings);
        MainWindowViewModel vm = h.ViewModel;
        await vm.InitializeAsync();
        vm.SelectedSpeakerMode = SpeakerCaptureMode.Microphone;
        vm.SelectedMicrophone = vm.Microphones.Single();
        Assert.Equal("Headphones (Test Device)", vm.OutputDeviceLabel[8..]);

        await StartAndWaitForRecordingAsync(h);
        h.Backend.MicrophonesOverride = [new AudioDeviceInfo("fake-mic-2", "Default Mic", true, true)];
        h.Probe.Device = new OutputDeviceInfo("Laptop Speakers", OutputDeviceKind.Speakers);
        h.Backend.RaiseDevicesChanged();
        await Wait.UntilAsync(() => vm.Microphones.Any(m => m.Id == "fake-mic-2"), what: "microphone list refresh");

        Assert.Equal("fake-mic", vm.SelectedMicrophone?.Id);
        Assert.Contains(vm.Microphones, m => m.Id == "fake-mic");
        Assert.Contains("Speakers", vm.OutputDeviceLabel);

        await StopAndWaitAsync(h);
        await Wait.UntilAsync(() => vm.SelectedMicrophone?.Id == "fake-mic-2" && vm.OutputDeviceLabel.Contains("Speakers"), what: "device lists refresh after recording");
    }

    [Fact]
    public async Task MissingSavedMicrophone_ShowsNoticeNamingReplacement_WhileIdleAndAfterStart()
    {
        var settings = new InMemorySettingsService(new AppSettings
        {
            ConsentAcknowledged = true,
            DefaultMicrophoneId = "mic-missing",
        });
        await using var h = new VmHarness(settings: settings);
        h.Backend.MicrophonesOverride =
        [
            new AudioDeviceInfo("mic-default", "Built-in Microphone", true, true),
            new AudioDeviceInfo("mic-other", "USB Microphone", false, false),
        ];
        MainWindowViewModel vm = h.ViewModel;

        await vm.InitializeAsync();

        Assert.Equal("mic-default", vm.SelectedMicrophone?.Id);
        Assert.Equal("mic-missing", settings.Stored.DefaultMicrophoneId);
        Assert.Contains("not connected", vm.MicrophoneStatus, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("Built-in Microphone", vm.MicrophoneStatus);

        await StartAndWaitForRecordingAsync(h);
        Assert.Contains("not connected", vm.MicrophoneStatus, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("Built-in Microphone", vm.MicrophoneStatus);
        await StopAndWaitAsync(h);
    }

    [Fact]
    public async Task NewlyConnectedDefaultMicrophone_DoesNotReplaceCurrentSelectionWithoutSavedChoice()
    {
        var settings = new InMemorySettingsService(new AppSettings
        {
            ConsentAcknowledged = true,
            DefaultMicrophoneId = null,
        });
        await using var h = new VmHarness(settings: settings);
        var microphoneA = new AudioDeviceInfo("mic-a", "Built-in Microphone", true, true);
        var microphoneB = new AudioDeviceInfo("mic-b", "USB Microphone", true, false);
        h.Backend.MicrophonesOverride = [microphoneA];
        MainWindowViewModel vm = h.ViewModel;
        await vm.InitializeAsync();
        Assert.Equal("mic-a", vm.SelectedMicrophone?.Id);

        h.Backend.MicrophonesOverride = [microphoneB, microphoneA];
        h.Backend.RaiseDevicesChanged();
        await Wait.UntilAsync(() => vm.Microphones.Any(m => m.Id == "mic-b"), what: "new microphone loaded");

        Assert.Equal("mic-a", vm.SelectedMicrophone?.Id);
        Assert.Null(settings.Stored.DefaultMicrophoneId);
    }

    [Fact]
    public async Task Start_WhenSelectedMicrophoneDisappeared_ReloadsOnceAndUsesDefault()
    {
        await using var h = new VmHarness(settings: new InMemorySettingsService(BaseSettings()));
        MainWindowViewModel vm = h.ViewModel;
        await vm.InitializeAsync();
        vm.SelectedSpeakerMode = SpeakerCaptureMode.Microphone;
        vm.SelectedMicrophone = vm.Microphones.Single();

        h.Backend.MicrophonesOverride = [new AudioDeviceInfo("fake-mic-2", "Default Mic", true, true)];
        await StartAndWaitForRecordingAsync(h);

        Assert.Equal(RecordingState.Recording, vm.State);
        Assert.Equal("fake-mic-2", vm.SelectedMicrophone?.Id);
        Assert.Null(vm.ErrorMessage);
        await StopAndWaitAsync(h);
    }

    [Fact]
    public async Task TerminalFault_DoesNotDuplicateMessageInBothBanners()
    {
        await using var h = new VmHarness(settings: new InMemorySettingsService(BaseSettings()));
        MainWindowViewModel vm = h.ViewModel;
        await vm.InitializeAsync();
        await StartAndWaitForRecordingAsync(h);

        const string text = "The recording could not be recovered";
        h.Backend.CreatedSources[0].SimulateFault(FaultKind.Other, text, terminal: true);
        await Wait.UntilAsync(() => !vm.IsActive, what: "recording stops after terminal fault");

        string combined = $"{vm.ErrorMessage}|{vm.ResilienceMessage}";
        int occurrences = combined.Split(text, StringSplitOptions.None).Length - 1;
        Assert.True(occurrences >= 1, $"Expected the fault text in one banner, got: {combined}");
        Assert.False(vm.ErrorMessage is not null && vm.ResilienceMessage is not null
            && vm.ResilienceMessage.Contains(text, StringComparison.Ordinal)
            && vm.ErrorMessage.Contains(text, StringComparison.Ordinal),
            $"Same message shown in both banners: error={vm.ErrorMessage} resilience={vm.ResilienceMessage}");
        if (vm.ResilienceMessage is not null)
            Assert.DoesNotContain(text + ". " + text, vm.ResilienceMessage);
    }

    [Fact]
    public async Task SystemSilentWhileMicrophoneHasAudio_ShowsSystemSilenceWarning_WithSwitchOffer()
    {
        await using var h = new VmHarness(
            backend: new FakeAudioCaptureBackend(new FakeBackendOptions(SystemSilent: true, MicrophoneSilent: false)),
            settings: new InMemorySettingsService(BaseSettings()),
            silenceSeconds: 0.25,
            zeroSignalSeconds: 10);
        MainWindowViewModel vm = h.ViewModel;

        await StartAndWaitForRecordingAsync(h);
        await Wait.UntilAsync(() => vm.WarningMessage is not null, what: "system silence warning");
        await Task.Delay(300);

        Assert.Contains("No audio has been detected", vm.WarningMessage);
        Assert.Contains("Nothing may be playing", vm.WarningMessage);
        Assert.True(vm.ShowSwitchToMicrophoneOffer);
        await StopAndWaitAsync(h);
    }

    [Fact]
    public async Task MicrophoneSilentWhileSystemHasAudio_ShowsMicrophoneWarning_WithoutSwitchOffer()
    {
        await using var h = new VmHarness(
            backend: new FakeAudioCaptureBackend(new FakeBackendOptions(SystemSilent: false, MicrophoneSilent: true)),
            settings: new InMemorySettingsService(BaseSettings()),
            silenceSeconds: 0.25,
            zeroSignalSeconds: 10);
        MainWindowViewModel vm = h.ViewModel;

        await StartAndWaitForRecordingAsync(h);
        await Wait.UntilAsync(() => vm.WarningMessage is not null, what: "microphone silence warning");
        await Task.Delay(300);

        Assert.Contains("No audio has been detected", vm.WarningMessage);
        Assert.Contains("right microphone", vm.WarningMessage);
        Assert.False(vm.ShowSwitchToMicrophoneOffer);
        await StopAndWaitAsync(h);
    }

    [Fact]
    public async Task BothSourcesSilent_ShowsBothWarnings()
    {
        await using var h = new VmHarness(
            backend: new FakeAudioCaptureBackend(new FakeBackendOptions(Silent: true)),
            settings: new InMemorySettingsService(BaseSettings()),
            silenceSeconds: 0.25,
            zeroSignalSeconds: 10);
        MainWindowViewModel vm = h.ViewModel;

        await StartAndWaitForRecordingAsync(h);
        await Wait.UntilAsync(
            () => vm.WarningMessage is not null
                && vm.WarningMessage.Contains("Nothing may be playing", StringComparison.Ordinal)
                && vm.WarningMessage.Contains("right microphone", StringComparison.Ordinal),
            what: "both silence warnings");

        Assert.True(vm.ShowSwitchToMicrophoneOffer);
        await StopAndWaitAsync(h);
    }

    [Fact]
    public async Task NoSignalHint_IsSourceSilenceWarning_NotResilience_AndPermissionDeniedStillShown()
    {
        await using var h = new VmHarness(
            backend: new FakeAudioCaptureBackend(new FakeBackendOptions(Silent: true)),
            settings: new InMemorySettingsService(BaseSettings()),
            silenceSeconds: 30,
            zeroSignalSeconds: 30);
        MainWindowViewModel vm = h.ViewModel;
        await StartAndWaitForRecordingAsync(h);
        FakeAudioSource system = h.Backend.CreatedSources.First(s => s.Kind == RecordingSourceKind.System);

        system.SimulateFault(FaultKind.NoSignal, "No audio samples have arrived from system audio.", terminal: false);
        await Wait.UntilAsync(() => vm.WarningMessage?.Contains("No audio samples") == true, what: "no-signal warning");
        Assert.Null(vm.ResilienceMessage);
        Assert.True(vm.HasWarningBanner);

        system.SimulateFault(FaultKind.NoSignal, "Replacement hint for system audio.", terminal: false);
        await Wait.UntilAsync(() => vm.WarningMessage?.Contains("Replacement hint") == true, what: "replacement hint");
        Assert.DoesNotContain("No audio samples", vm.WarningMessage ?? string.Empty);

        system.SimulateFault(FaultKind.PermissionDenied, "System audio permission was denied.", terminal: false);
        await Wait.UntilAsync(() => vm.WarningMessage?.Contains("permission was denied") == true, what: "permission message");
        Assert.Null(vm.ResilienceMessage);
        await StopAndWaitAsync(h);
    }

    [Fact]
    public async Task SilenceWarning_KeepsOtherWarnings()
    {
        await using var h = new VmHarness(
            backend: new FakeAudioCaptureBackend(new FakeBackendOptions(Silent: true)),
            settings: new InMemorySettingsService(BaseSettings()),
            silenceSeconds: 30,
            zeroSignalSeconds: 30);
        MainWindowViewModel vm = h.ViewModel;
        await StartAndWaitForRecordingAsync(h);
        FakeAudioSource system = h.Backend.CreatedSources.First(s => s.Kind == RecordingSourceKind.System);

        system.SimulateFault(FaultKind.DiskSpace, "Disk space is low. Free up space soon.", terminal: false);
        await Wait.UntilAsync(() => vm.WarningMessage?.Contains("Disk space is low") == true, what: "disk warning");

        system.SimulateFault(FaultKind.NoSignal, "No audio samples have arrived from system audio.", terminal: false);
        await Wait.UntilAsync(() => vm.WarningMessage?.Contains("No audio samples") == true, what: "no-signal warning");

        Assert.Contains("Disk space is low", vm.WarningMessage);
        Assert.Contains("No audio samples", vm.WarningMessage);
        await StopAndWaitAsync(h);
    }

    [Fact]
    public async Task SilenceWarning_NotAddedWhenSourcePermissionDenied()
    {
        await using var h = new VmHarness(
            backend: new FakeAudioCaptureBackend(new FakeBackendOptions(Silent: true)),
            settings: new InMemorySettingsService(BaseSettings()),
            silenceSeconds: 30,
            zeroSignalSeconds: 30);
        MainWindowViewModel vm = h.ViewModel;
        await StartAndWaitForRecordingAsync(h);
        FakeAudioSource system = h.Backend.CreatedSources.First(s => s.Kind == RecordingSourceKind.System);

        system.SimulateFault(FaultKind.PermissionDenied, "System audio permission was denied.", terminal: false);
        await Wait.UntilAsync(() => vm.WarningMessage?.Contains("permission was denied") == true, what: "permission message");

        system.SimulateFault(FaultKind.NoSignal, "No audio samples have arrived from system audio.", terminal: false);
        system.SimulateFault(FaultKind.DeviceChanged, "System audio is back.", terminal: false, isRecovery: true);
        await Wait.UntilAsync(() => vm.NoticeMessage?.Contains("System audio is back") == true, what: "recovery notice");

        Assert.Contains("permission was denied", vm.WarningMessage);
        Assert.DoesNotContain("No audio samples", vm.WarningMessage ?? string.Empty);
        await StopAndWaitAsync(h);
    }

    [Fact]
    public async Task NoSignalHint_HiddenForMicrophoneThatAlreadyDeliveredSound()
    {
        await using var h = new VmHarness(
            settings: new InMemorySettingsService(BaseSettings()),
            silenceSeconds: 30,
            zeroSignalSeconds: 30);
        MainWindowViewModel vm = h.ViewModel;
        vm.SelectedSpeakerMode = SpeakerCaptureMode.Microphone;
        await StartAndWaitForRecordingAsync(h);
        await Wait.UntilAsync(() => vm.Tracks.Any(t => t.Level > 0), what: "microphone sound");
        FakeAudioSource microphone = h.Backend.CreatedSources.First(s => s.Kind == RecordingSourceKind.Microphone);

        microphone.SimulateFault(FaultKind.NoSignal, "No audio samples have arrived from \"Microphone (fake)\".", terminal: false);
        await Task.Delay(250);

        Assert.Null(vm.WarningMessage);
        Assert.Null(vm.ResilienceMessage);

        microphone.SimulateFault(FaultKind.PermissionDenied, "Microphone permission was denied.", terminal: false);
        await Wait.UntilAsync(() => vm.WarningMessage?.Contains("permission was denied") == true, what: "microphone permission");
        await StopAndWaitAsync(h);
    }

    [Fact]
    public async Task NoSignalHint_OnSilentMicrophone_ClearsWhenSoundArrives()
    {
        await using var h = new VmHarness(
            backend: new FakeAudioCaptureBackend(new FakeBackendOptions(MicrophoneInitialDelayMilliseconds: 800)),
            settings: new InMemorySettingsService(BaseSettings()),
            silenceSeconds: 30,
            zeroSignalSeconds: 30);
        MainWindowViewModel vm = h.ViewModel;
        vm.SelectedSpeakerMode = SpeakerCaptureMode.Microphone;
        await StartAndWaitForRecordingAsync(h);
        FakeAudioSource microphone = h.Backend.CreatedSources.First(s => s.Kind == RecordingSourceKind.Microphone);

        microphone.SimulateFault(FaultKind.NoSignal, "No audio samples have arrived from \"Microphone (fake)\".", terminal: false);
        await Wait.UntilAsync(() => vm.WarningMessage?.Contains("No audio samples") == true, what: "no-signal warning");
        Assert.Null(vm.ResilienceMessage);

        await Wait.UntilAsync(
            () => vm.WarningMessage is null && vm.Tracks.Any(t => t.Level > 0),
            what: "warning clears when sound arrives");
        await StopAndWaitAsync(h);
    }

    [Fact]
    public async Task TrayUpdates_DuringTenSecondsOfRecording_OnlyOnStateChangeOnLinux()
    {
        var tray = new FakeTrayIndicator();
        await using var h = new VmHarness(
            settings: new InMemorySettingsService(BaseSettings()),
            tray: tray,
            silenceSeconds: 30,
            zeroSignalSeconds: 30);
        MainWindowViewModel vm = h.ViewModel;

        await StartAndWaitForRecordingAsync(h);
        Assert.Equal(1, tray.ShowCount);
        string? initial = tray.LastStatusText;
        Assert.NotNull(initial);
        if (OperatingSystem.IsLinux())
            Assert.Equal($"Recording - {TezaSoe.SystemAudioRecording.Core.AppConstants.Name}", initial);
        else
            Assert.Contains("Recording 00:0", initial);
        int updatesWhenRecordingStarted = tray.UpdateCount;

        await Wait.UntilAsync(() => vm.Elapsed >= TimeSpan.FromSeconds(10), timeoutMilliseconds: 15_000, what: "ten seconds of recording");

        if (OperatingSystem.IsLinux())
        {
            Assert.Equal(updatesWhenRecordingStarted, tray.UpdateCount);
            Assert.Equal(initial, tray.LastStatusText);
        }
        else
        {
            Assert.InRange(tray.UpdateCount - updatesWhenRecordingStarted, 8, 12);
        }

        vm.PauseCommand.Execute(null);
        await Wait.UntilAsync(() => vm.State == RecordingState.Paused, what: "recording paused");
        int updatesAtPause = tray.UpdateCount;
        if (OperatingSystem.IsLinux())
            Assert.Equal($"Paused - {TezaSoe.SystemAudioRecording.Core.AppConstants.Name}", tray.LastStatusText);
        else
            Assert.Contains("Paused", tray.LastStatusText);

        await Task.Delay(200);
        Assert.Equal(updatesAtPause, tray.UpdateCount);

        vm.ResumeCommand.Execute(null);
        await Wait.UntilAsync(() => vm.State == RecordingState.Recording, what: "recording resumed");
        Assert.Equal(updatesAtPause + 1, tray.UpdateCount);
        if (OperatingSystem.IsLinux())
            Assert.Equal($"Recording - {TezaSoe.SystemAudioRecording.Core.AppConstants.Name}", tray.LastStatusText);
        await StopAndWaitAsync(h);
    }

    [Fact]
    public async Task LiveOutageAndRecoveryNotices_ClearWhenRecordingEnds_AndDiskWarningIsNotFinalBanner()
    {
        var disk = new FakeDiskSpaceProvider();
        await using var h = new VmHarness(
            settings: new InMemorySettingsService(BaseSettings()),
            diskSpace: disk,
            lowDiskWarnBytes: 200L * 1024 * 1024,
            lowDiskStopBytes: 20L * 1024 * 1024,
            diskCheckInterval: TimeSpan.FromMilliseconds(40));
        MainWindowViewModel vm = h.ViewModel;
        await StartAndWaitForRecordingAsync(h);
        FakeAudioSource system = h.Backend.CreatedSources.First(s => s.Kind == RecordingSourceKind.System);

        system.SimulateFault(FaultKind.DeviceChanged, "System audio is reconnecting.", terminal: false);
        await Wait.UntilAsync(() => vm.ResilienceMessage?.Contains("reconnecting") == true, what: "system outage");
        system.SimulateFault(FaultKind.DeviceChanged, "The output device is back.", terminal: false, isRecovery: true);
        await Wait.UntilAsync(() => vm.NoticeMessage?.Contains("output device is back") == true, what: "recovery notice");

        disk.AvailableBytes = 150L * 1024 * 1024;
        await Wait.UntilAsync(() => vm.WarningMessage?.Contains("Disk space is low", StringComparison.OrdinalIgnoreCase) == true, what: "low-disk warning");
        Assert.Null(vm.ResilienceMessage);

        system.SimulateFault(FaultKind.PermissionDenied, "The audio device was removed.", terminal: true);
        await Wait.UntilAsync(() => !vm.IsActive, what: "recording ended on terminal failure");

        Assert.Contains("device was removed", vm.ResilienceMessage ?? string.Empty);
        Assert.DoesNotContain("output device is back", vm.NoticeMessage ?? string.Empty);
        Assert.DoesNotContain("Disk space is low", vm.ResilienceMessage ?? string.Empty, StringComparison.OrdinalIgnoreCase);
    }
}
