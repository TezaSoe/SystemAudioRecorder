using System.IO;
using SystemAudioRecording.App.Services;
using SystemAudioRecording.App.ViewModels;
using SystemAudioRecording.Core.Audio;
using SystemAudioRecording.Core.Conversion;
using SystemAudioRecording.Core.Models;
using SystemAudioRecording.Core.Recording;
using SystemAudioRecording.Core.Settings;
using Xunit;

namespace SystemAudioRecording.App.Tests;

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

        vm.SelectedApp = vm.Apps[1];
        Assert.Equal("fake-b", h.Settings.Stored.DefaultApplicationId);

        h.Backend.ApplicationAvailable = false;
        await vm.RefreshAppsCommand.ExecuteAsync(null);

        Assert.Empty(vm.Apps);
        Assert.Null(vm.SelectedApp);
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
            backend: new FakeAudioCaptureBackend(new FakeBackendOptions(Silent: true)),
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

    // Silence warning and switch offer (R13, R22)

    [Fact]
    public async Task SilentLoopback_RaisesWarningWithSwitchOffer_AndStopsIntoMicrophoneMode()
    {
        await using var h = new VmHarness(
            backend: new FakeAudioCaptureBackend(new FakeBackendOptions(Silent: true)),
            settings: new InMemorySettingsService(BaseSettings()),
            silenceSeconds: 0.25,
            zeroSignalSeconds: 10);
        MainWindowViewModel vm = h.ViewModel;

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
    public async Task StartFailure_PermissionDenied_ShowsSystemSettingsLinkAndOffersMicrophoneMode()
    {
        await using var h = new VmHarness(settings: new InMemorySettingsService(BaseSettings()));
        MainWindowViewModel vm = h.ViewModel;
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
            backend: new FakeAudioCaptureBackend(new FakeBackendOptions(Silent: true)),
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
}
