using System.IO;
using System.Reflection;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Avalonia.VisualTree;
using SystemAudioRecorder.App.Services;
using SystemAudioRecorder.App.ViewModels;
using TezaSoe.SystemAudioRecording.Core.Audio;
using TezaSoe.SystemAudioRecording.Core.Models;
using TezaSoe.SystemAudioRecording.Core.Recording;
using TezaSoe.SystemAudioRecording.Core.Settings;
using Xunit;

[assembly: AvaloniaTestApplication(typeof(SystemAudioRecorder.App.Tests.HeadlessTestAppBuilder))]

namespace SystemAudioRecorder.App.Tests;

public static class HeadlessTestAppBuilder
{
    public static AppBuilder BuildAvaloniaApp() =>
        AppBuilder.Configure<SystemAudioRecorder.App.App>()
            .UseSkia()
            .UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false });
}

public class HeadlessUiTests
{
    private static (MainWindow Window, MainWindowViewModel ViewModel, VmHarness Harness) ShowWindow(AppSettings? settings = null, ITrayIndicator? withTray = null)
    {
        var harness = new VmHarness(settings: new InMemorySettingsService(settings ?? new AppSettings { ConsentAcknowledged = true }), tray: withTray);
        var vm = new MainWindowViewModel(harness.Backend, harness.Settings, harness.Shell, harness.Probe, new AvaloniaUiDispatcher(), tray: withTray);
        var window = new MainWindow(vm);
        window.Show();
        Dispatcher.UIThread.RunJobs();
        return (window, vm, harness);
    }

    [AvaloniaFact]
    public void MainWindow_RendersAtDesktopAndNarrowWidths_WithExpectedContent()
    {
        (MainWindow window, MainWindowViewModel vm, VmHarness harness) = ShowWindow();
        try
        {
            window.Width = 1280;
            window.Height = 800;
            Dispatcher.UIThread.RunJobs();
            var desktopFrame = window.CaptureRenderedFrame();
            Assert.NotNull(desktopFrame);
            Assert.True(desktopFrame!.PixelSize.Width > 0 && desktopFrame.PixelSize.Height > 0);
            Assert.Equal("System Audio Recorder", window.Title);
            window.Width = 680;
            window.Height = 560;
            Dispatcher.UIThread.RunJobs();
            var narrowFrame = window.CaptureRenderedFrame();
            Assert.NotNull(narrowFrame);
            Assert.Equal(680, window.ClientSize.Width);

            List<string> texts = window.GetVisualDescendants().OfType<TextBlock>()
                .Select(t => t.Text ?? string.Empty)
                .ToList();
            Assert.Contains("System Audio Recorder", texts);
            Assert.Contains("AUDIO SOURCE", texts);
            Assert.Contains("OUTPUT", texts);
            Assert.Contains("RECORDING", texts);
            Assert.Contains(texts, t => t.Contains("consent", StringComparison.OrdinalIgnoreCase));
            Assert.Contains("Start", window.GetVisualDescendants().OfType<Button>().Select(b => b.Content?.ToString()));

            // The transport and source controls reflect the view model.
            Assert.True(vm.IsSystemAudioModeSelected);
            Assert.True(vm.IsScopeSystemSelected);
            Assert.Equal("Ready", vm.StateText);
        }
        finally
        {
            window.Close();
            harness.DisposeAsync().AsTask().GetAwaiter().GetResult();
        }
    }

    [AvaloniaFact]
    public void OutputSizeHint_ShowsTotalForAllFiles_AndUpdatesWhenMicrophoneIsUnticked()
    {
        (MainWindow window, MainWindowViewModel vm, VmHarness harness) = ShowWindow();
        try
        {
            Assert.True(vm.IsScopeSystemSelected);
            Assert.True(vm.MicrophoneEnabled);
            Assert.Equal(OutputMode.Separate, vm.EffectiveOutputMode);
            Assert.Equal(RecordingFormat.Wav, vm.SelectedFormatChoice?.Value);
            Assert.Contains("1382 MB per hour for 2 files", vm.FormatSizeHint);

            TextBlock? hint = window.GetVisualDescendants().OfType<TextBlock>()
                .FirstOrDefault(t => t.Text == vm.FormatSizeHint);
            Assert.NotNull(hint);
            Assert.True(hint!.IsEffectivelyVisible);

            CheckBox microphone = window.GetVisualDescendants().OfType<CheckBox>()
                .First(c => Equals(c.Content, "Record microphone"));
            microphone.IsChecked = false;
            Dispatcher.UIThread.RunJobs();

            Assert.Contains("691 MB per hour", vm.FormatSizeHint);
            Assert.DoesNotContain("1382", vm.FormatSizeHint);
            Assert.Equal(vm.FormatSizeHint, hint.Text);
        }
        finally
        {
            window.Close();
            harness.DisposeAsync().AsTask().GetAwaiter().GetResult();
        }
    }

    [AvaloniaFact]
    public void ConsentOverlay_IsShownUntilAccepted()
    {
        (MainWindow window, MainWindowViewModel vm, VmHarness harness) = ShowWindow(new AppSettings());
        try
        {
            Dispatcher.UIThread.RunJobs();
            List<string> texts = window.GetVisualDescendants().OfType<TextBlock>()
                .Select(t => t.Text ?? string.Empty)
                .ToList();
            Assert.Contains("Before you record", texts);

            vm.AcceptConsentCommand.Execute(null);
            Dispatcher.UIThread.RunJobs();

            Assert.False(vm.IsConsentRequired);
            var consentText = window.GetVisualDescendants().OfType<TextBlock>().First(t => t.Text == "Before you record");
            Assert.False(consentText.IsEffectivelyVisible);
        }
        finally
        {
            window.Close();
            harness.DisposeAsync().AsTask().GetAwaiter().GetResult();
        }
    }

    [AvaloniaFact]
    public void MicrophoneMode_RendersAndHidesSystemSourceChoices()
    {
        (MainWindow window, MainWindowViewModel vm, VmHarness harness) = ShowWindow();
        try
        {
            var radios = window.GetVisualDescendants().OfType<RadioButton>().ToList();
            RadioButton micModeRadio = radios.First(r => r.Content is StackPanel panel
                && panel.Children.OfType<TextBlock>().Any(t => t.Text == "Microphone (acoustic)"));
            RadioButton systemModeRadio = radios.First(r => r.Content is StackPanel panel
                && panel.Children.OfType<TextBlock>().Any(t => t.Text == "System audio (loopback)"));
            RadioButton wholeSystemRadio = radios.First(r => Equals(r.Content, "Whole system"));
            RadioButton oneAppRadio = radios.First(r => Equals(r.Content, "One app"));
            RadioButton noneRadio = radios.First(r => Equals(r.Content, "None (microphone only)"));

            Assert.True(systemModeRadio.IsEffectivelyVisible && systemModeRadio.IsEffectivelyEnabled);
            Assert.True(micModeRadio.IsEffectivelyEnabled);
            Assert.True(wholeSystemRadio.IsEffectivelyVisible && wholeSystemRadio.IsEffectivelyEnabled);
            Assert.True(oneAppRadio.IsEffectivelyVisible);
            Assert.True(noneRadio.IsEffectivelyVisible);

            vm.IsMicrophoneModeSelected = true;
            Dispatcher.UIThread.RunJobs();

            Assert.True(vm.IsMicrophoneMode);
            // The mode toggle stays usable so the user can switch back to system audio.
            Assert.True(systemModeRadio.IsEffectivelyEnabled);
            Assert.True(micModeRadio.IsEffectivelyEnabled);
            // The system/app source choices are hidden (and disabled in the view model) in microphone mode.
            Assert.False(wholeSystemRadio.IsEffectivelyVisible);
            Assert.False(oneAppRadio.IsEffectivelyVisible);
            Assert.False(noneRadio.IsEffectivelyVisible);
            Assert.False(vm.IsSystemSourceRadioEnabled);
            Assert.Contains(window.GetVisualDescendants().OfType<TextBlock>(), t => t.Text == "The microphone records speakers and your voice in one track. The system/app source and separate tracks are turned off in this mode.");
        }
        finally
        {
            window.Close();
            harness.DisposeAsync().AsTask().GetAwaiter().GetResult();
        }
    }

    private static ComboBox[] OutputCardCombos(MainWindow window)
    {
        TextBlock output = window.GetVisualDescendants().OfType<TextBlock>().First(t => t.Text == "OUTPUT");
        StackPanel card = output.GetVisualAncestors().OfType<StackPanel>().First();
        return card.GetVisualDescendants().OfType<ComboBox>().ToArray();
    }

    private static Choice<T> FindChoice<T>(ComboBox combo, Func<Choice<T>, bool> predicate) =>
        combo.ItemsSource!.Cast<Choice<T>>().First(predicate);

    private static void SelectChoice<T>(ComboBox combo, Func<Choice<T>, bool> predicate)
    {
        combo.SelectedItem = FindChoice(combo, predicate);
        Dispatcher.UIThread.RunJobs();
    }

    private static void AssertComboShows<T>(ComboBox combo, string expectedLabel)
    {
        Dispatcher.UIThread.RunJobs();
        Choice<T> selected = Assert.IsType<Choice<T>>(combo.SelectedItem);
        Assert.Equal(expectedLabel, selected.Label);
        Assert.True(combo.SelectedIndex >= 0);
        Assert.Contains(selected, combo.ItemsSource!.Cast<Choice<T>>());
        Assert.True(combo.IsEffectivelyVisible);
    }

    private static FormatChoice FindFormatChoice(ComboBox combo, Func<FormatChoice, bool> predicate) =>
        combo.ItemsSource!.Cast<FormatChoice>().First(predicate);

    private static void SelectFormatChoice(ComboBox combo, Func<FormatChoice, bool> predicate)
    {
        combo.SelectedItem = FindFormatChoice(combo, predicate);
        Dispatcher.UIThread.RunJobs();
    }

    private static void AssertFormatComboShows(ComboBox combo, string expectedLabel)
    {
        Dispatcher.UIThread.RunJobs();
        FormatChoice selected = Assert.IsType<FormatChoice>(combo.SelectedItem);
        Assert.Equal(expectedLabel, selected.Label);
        Assert.True(combo.SelectedIndex >= 0);
        Assert.Contains(selected, combo.ItemsSource!.Cast<FormatChoice>());
        Assert.True(combo.IsEffectivelyVisible);
    }

    [AvaloniaFact]
    public void FormatAndBitrateComboBoxes_KeepSelectionThroughEveryChange()
    {
        (MainWindow window, MainWindowViewModel vm, VmHarness harness) = ShowWindow();
        try
        {
            ComboBox[] combos = OutputCardCombos(window);
            Assert.Equal(3, combos.Length);
            ComboBox formatCombo = combos[1];
            ComboBox bitrateCombo = combos[2];
            AssertFormatComboShows(formatCombo, "WAV (lossless) — ~691 MB per hour per file");
            Assert.False(bitrateCombo.IsEffectivelyVisible);

            SelectFormatChoice(formatCombo, c => c.Value == RecordingFormat.Opus);
            Assert.Equal(RecordingFormat.Opus, vm.SelectedFormatChoice?.Value);
            Assert.True(bitrateCombo.IsEffectivelyVisible);
            AssertFormatComboShows(formatCombo, "Opus — ~43 MB per hour per file at 96 kbps");
            AssertComboShows<int>(bitrateCombo, "96 kbps — ~43 MB per hour per file");

            SelectChoice<int>(bitrateCombo, c => c.Value == 192);
            Assert.Equal(192, vm.SelectedBitrateChoice?.Value);
            AssertFormatComboShows(formatCombo, "Opus — ~86 MB per hour per file at 192 kbps");
            AssertComboShows<int>(bitrateCombo, "192 kbps — ~86 MB per hour per file");

            SelectFormatChoice(formatCombo, c => c.Value == RecordingFormat.Mp3);
            Assert.Equal(RecordingFormat.Mp3, vm.SelectedFormatChoice?.Value);
            AssertFormatComboShows(formatCombo, "MP3 — ~86 MB per hour per file at 192 kbps");
            AssertComboShows<int>(bitrateCombo, "192 kbps — ~86 MB per hour per file");

            SelectChoice<int>(bitrateCombo, c => c.Value == 128);
            Assert.Equal(128, vm.SelectedBitrateChoice?.Value);
            AssertFormatComboShows(formatCombo, "MP3 — ~58 MB per hour per file at 128 kbps");
            AssertComboShows<int>(bitrateCombo, "128 kbps — ~58 MB per hour per file");

            SelectFormatChoice(formatCombo, c => c.Value == RecordingFormat.Opus);
            Assert.Equal(RecordingFormat.Opus, vm.SelectedFormatChoice?.Value);
            AssertFormatComboShows(formatCombo, "Opus — ~86 MB per hour per file at 192 kbps");
            AssertComboShows<int>(bitrateCombo, "192 kbps — ~86 MB per hour per file");
        }
        finally
        {
            window.Close();
            harness.DisposeAsync().AsTask().GetAwaiter().GetResult();
        }
    }

    private static RadioButton FindModeRadio(MainWindow window, string label) =>
        window.GetVisualDescendants().OfType<RadioButton>()
            .First(r => r.Content is StackPanel panel
                && panel.Children.OfType<TextBlock>().Any(t => t.Text == label));

    [AvaloniaFact]
    public void OutputModeComboBox_FollowsMicrophoneModeAndRestoresSavedChoice()
    {
        var saved = new AppSettings
        {
            ConsentAcknowledged = true,
            OutputMode = OutputMode.Both,
            SpeakerCaptureMode = SpeakerCaptureMode.SystemAudio,
        };
        (MainWindow window, MainWindowViewModel vm, VmHarness harness) = ShowWindow(saved);
        try
        {
            ComboBox tracksCombo = OutputCardCombos(window)[0];
            AssertComboShows<OutputMode>(tracksCombo, "Separate tracks and a mix");

            RadioButton micRadio = FindModeRadio(window, "Microphone (acoustic)");
            micRadio.IsChecked = true;
            Dispatcher.UIThread.RunJobs();

            Assert.True(vm.IsMicrophoneMode);
            AssertComboShows<OutputMode>(tracksCombo, "Mixed track (microphone only)");
            Assert.Equal(OutputMode.Both, harness.Settings.Stored.OutputMode);

            RadioButton systemRadio = FindModeRadio(window, "System audio (loopback)");
            systemRadio.IsChecked = true;
            Dispatcher.UIThread.RunJobs();

            Assert.True(vm.IsSystemAudioMode);
            AssertComboShows<OutputMode>(tracksCombo, "Separate tracks and a mix");
            Assert.Equal(OutputMode.Both, harness.Settings.Stored.OutputMode);

            for (int i = 0; i < 3; i++)
            {
                micRadio.IsChecked = true;
                Dispatcher.UIThread.RunJobs();
                AssertComboShows<OutputMode>(tracksCombo, "Mixed track (microphone only)");
                systemRadio.IsChecked = true;
                Dispatcher.UIThread.RunJobs();
                AssertComboShows<OutputMode>(tracksCombo, "Separate tracks and a mix");
            }
            Assert.Equal(OutputMode.Both, harness.Settings.Stored.OutputMode);
        }
        finally
        {
            window.Close();
            harness.DisposeAsync().AsTask().GetAwaiter().GetResult();
        }
    }

    [AvaloniaFact]
    public async Task OutputModeComboBox_StartingInMicrophoneModeAndSwitchingThroughOffer()
    {
        var saved = new AppSettings
        {
            ConsentAcknowledged = true,
            OutputMode = OutputMode.Separate,
            SpeakerCaptureMode = SpeakerCaptureMode.Microphone,
        };
        (MainWindow window, MainWindowViewModel vm, VmHarness harness) = ShowWindow(saved);
        try
        {
            ComboBox tracksCombo = OutputCardCombos(window)[0];
            Assert.True(vm.IsMicrophoneMode);
            AssertComboShows<OutputMode>(tracksCombo, "Mixed track (microphone only)");

            RadioButton systemRadio = FindModeRadio(window, "System audio (loopback)");
            systemRadio.IsChecked = true;
            Dispatcher.UIThread.RunJobs();
            AssertComboShows<OutputMode>(tracksCombo, "Separate tracks");
        }
        finally
        {
            window.Close();
            harness.DisposeAsync().AsTask().GetAwaiter().GetResult();
        }

        var h = new VmHarness(
            backend: new FakeAudioCaptureBackend(new FakeBackendOptions(Silent: true)),
            settings: new InMemorySettingsService(new AppSettings
            {
                ConsentAcknowledged = true,
                OutputMode = OutputMode.Separate,
                SpeakerCaptureMode = SpeakerCaptureMode.SystemAudio,
            }),
            silenceSeconds: 0.25,
            zeroSignalSeconds: 10);
        h.Probe.Device = new OutputDeviceInfo("Test Speakers", OutputDeviceKind.Speakers);
        MainWindowViewModel offerVm = new(h.Backend, h.Settings, h.Shell, h.Probe, new AvaloniaUiDispatcher(), h.Engine);
        await offerVm.InitializeAsync();
        var offerWindow = new MainWindow(offerVm);
        offerWindow.Show();
        Dispatcher.UIThread.RunJobs();
        try
        {
            ComboBox tracksCombo = OutputCardCombos(offerWindow)[0];
            AssertComboShows<OutputMode>(tracksCombo, "Separate tracks");

            await offerVm.StartCommand.ExecuteAsync(null);
            await Wait.UntilAsync(() => offerVm.CanOfferSwitchToMicrophone, what: "switch offer");
            Dispatcher.UIThread.RunJobs();
            Button? switchButton = offerWindow.GetVisualDescendants().OfType<Button>()
                .FirstOrDefault(b => b.IsEffectivelyVisible && Equals(b.Content, "Stop and switch to microphone mode"));
            Assert.NotNull(switchButton);
            switchButton!.Command!.Execute(null);
            await Wait.UntilAsync(
                () => offerVm.IsMicrophoneMode && offerVm.State is RecordingState.Completed or RecordingState.Idle,
                what: "stop and switch to microphone mode");
            Dispatcher.UIThread.RunJobs();

            AssertComboShows<OutputMode>(tracksCombo, "Mixed track (microphone only)");
            Assert.Equal(OutputMode.Separate, h.Settings.Stored.OutputMode);
        }
        finally
        {
            offerWindow.Close();
            await h.DisposeAsync();
        }
    }

    private static (MainWindow Window, MainWindowViewModel ViewModel, VmHarness Harness) ShowWindowWithDevices(
        AudioDeviceInfo[] microphones,
        AppSettings settings)
    {
        var harness = new VmHarness(settings: new InMemorySettingsService(settings));
        harness.Backend.MicrophonesOverride = microphones;
        var vm = new MainWindowViewModel(
            harness.Backend, harness.Settings, harness.Shell, harness.Probe, new AvaloniaUiDispatcher(), harness.Engine);
        var window = new MainWindow(vm);
        window.Show();
        Dispatcher.UIThread.RunJobs();
        return (window, vm, harness);
    }

    [AvaloniaFact]
    public async Task WindowTitleAndHeader_ShowAppName_WhenIdleAndWhileRecording()
    {
        (MainWindow window, MainWindowViewModel vm, VmHarness harness) = ShowWindow();
        try
        {
            Assert.Equal("System Audio Recorder", window.Title);
            Assert.Contains(window.GetVisualDescendants().OfType<TextBlock>(), t => t.Text == "System Audio Recorder");

            await vm.StartCommand.ExecuteAsync(null);
            await Wait.UntilAsync(() => vm.State == RecordingState.Recording, what: "recording to start");
            Dispatcher.UIThread.RunJobs();

            Assert.Equal("● Recording — System Audio Recorder", window.Title);
            Assert.Contains(window.GetVisualDescendants().OfType<TextBlock>(), t => t.Text == "System Audio Recorder");
            Assert.Contains(window.GetVisualDescendants().OfType<TextBlock>(), t => t.Text == "Recording");

            await vm.StopCommand.ExecuteAsync(null);
            await Wait.UntilAsync(() => vm.State is not (RecordingState.Recording or RecordingState.Paused or RecordingState.Stopping or RecordingState.Converting), what: "recording to stop");
            Dispatcher.UIThread.RunJobs();
            Assert.DoesNotContain("System Audio Recording", window.Title);
        }
        finally
        {
            window.Close();
            harness.DisposeAsync().AsTask().GetAwaiter().GetResult();
        }
    }

    [AvaloniaFact]
    public async Task ConsentReminder_ExactlyOneVisibleInWindow()
    {
        (MainWindow window, MainWindowViewModel vm, VmHarness harness) = ShowWindowWithDevices(
            [],
            new AppSettings { ConsentAcknowledged = true });
        try
        {
            await vm.InitializeAsync();
            Dispatcher.UIThread.RunJobs();

            List<TextBlock> reminders = window.GetVisualDescendants().OfType<TextBlock>()
                .Where(t => t.IsEffectivelyVisible && t.Text?.Contains("Get the consent of everyone being recorded") == true)
                .ToList();
            Assert.Single(reminders);
        }
        finally
        {
            window.Close();
            harness.DisposeAsync().AsTask().GetAwaiter().GetResult();
        }
    }

    [AvaloniaFact]
    public async Task ReloadingMicrophoneList_KeepsUserSelectionAndSavedDefault()
    {
        var microphoneA = new AudioDeviceInfo("mic-a", "Built-in Microphone", true, true);
        var microphoneB = new AudioDeviceInfo("mic-b", "USB Microphone", false, false);
        (MainWindow window, MainWindowViewModel vm, VmHarness harness) = ShowWindowWithDevices(
            [microphoneA, microphoneB],
            new AppSettings { ConsentAcknowledged = true });
        try
        {
            await vm.InitializeAsync();
            Dispatcher.UIThread.RunJobs();
            Assert.Equal("mic-a", vm.SelectedMicrophone?.Id);

            ComboBox combo = window.GetVisualDescendants().OfType<ComboBox>()
                .First(c => c.IsEffectivelyVisible && ReferenceEquals(c.ItemsSource, vm.Microphones));
            MicrophoneChoice itemA = vm.Microphones.Single(m => m.Id == "mic-a");
            MicrophoneChoice itemB = vm.Microphones.Single(m => m.Id == "mic-b");
            combo.SelectedItem = itemB;
            Dispatcher.UIThread.RunJobs();
            Assert.Equal("mic-b", vm.SelectedMicrophone?.Id);
            Assert.Equal("mic-b", harness.Settings.Stored.DefaultMicrophoneId);

            var freshA = new AudioDeviceInfo("mic-a", "Built-in Microphone", true, true);
            var freshB = new AudioDeviceInfo("mic-b", "USB Microphone", false, false);
            harness.Backend.MicrophonesOverride = [freshA, freshB];
            harness.Backend.RaiseDevicesChanged();
            Dispatcher.UIThread.RunJobs();
            Dispatcher.UIThread.RunJobs();

            Assert.Equal("mic-b", vm.SelectedMicrophone?.Id);
            Assert.Equal("mic-b", harness.Settings.Stored.DefaultMicrophoneId);
            Assert.Same(itemB, vm.Microphones.Single(m => m.Id == "mic-b"));
            Assert.Same(itemA, vm.Microphones.Single(m => m.Id == "mic-a"));
            Assert.Contains("USB Microphone", VisibleComboText(combo));
        }
        finally
        {
            window.Close();
            harness.DisposeAsync().AsTask().GetAwaiter().GetResult();
        }
    }

    [AvaloniaFact]
    public async Task ReloadingAppList_KeepsUserSelectionAndSavedDefault()
    {
        var appA = new AudioAppInfo("app-a", "Music", "Music", 10, false);
        var appB = new AudioAppInfo("app-b", "Podcasts", "Podcasts", 11, true);
        (MainWindow window, MainWindowViewModel vm, VmHarness harness) = ShowWindowWithDevices(
            [],
            new AppSettings
            {
                ConsentAcknowledged = true,
                DefaultScope = CaptureScope.Application,
                DefaultApplicationId = "app-b",
            });
        harness.Backend.AppsOverride = [appA, appB];
        try
        {
            await vm.InitializeAsync();
            vm.IsScopeApplicationSelected = true;
            await vm.RefreshAppsAsync();
            Dispatcher.UIThread.RunJobs();
            Assert.Equal("app-b", vm.SelectedApp?.Id);

            ComboBox combo = window.GetVisualDescendants().OfType<ComboBox>()
                .First(c => c.IsEffectivelyVisible && ReferenceEquals(c.ItemsSource, vm.Apps));
            AppChoice itemA = vm.Apps.Single(a => a.Id == "app-a");
            AppChoice itemB = vm.Apps.Single(a => a.Id == "app-b");
            combo.SelectedItem = itemA;
            Dispatcher.UIThread.RunJobs();
            Assert.Equal("app-a", vm.SelectedApp?.Id);
            Assert.Equal("app-a", harness.Settings.Stored.DefaultApplicationId);

            var freshA = new AudioAppInfo("app-a", "Music", "Music", 10, false);
            var freshB = new AudioAppInfo("app-b", "Podcasts", "Podcasts", 11, true);
            harness.Backend.AppsOverride = [freshA, freshB];
            harness.Backend.RaiseAppsChanged();
            Dispatcher.UIThread.RunJobs();
            Dispatcher.UIThread.RunJobs();

            Assert.Equal("app-a", vm.SelectedApp?.Id);
            Assert.Equal("app-a", harness.Settings.Stored.DefaultApplicationId);
            Assert.Same(itemA, vm.Apps.Single(a => a.Id == "app-a"));
            Assert.Same(itemB, vm.Apps.Single(a => a.Id == "app-b"));
            Assert.Contains("Music", VisibleComboText(combo));
        }
        finally
        {
            window.Close();
            harness.DisposeAsync().AsTask().GetAwaiter().GetResult();
        }
    }

    [AvaloniaFact]
    public async Task AppBox_VisibleText_FollowsChosenApp_WhileIdle_StopsThenPlaysAgain()
    {
        var appA = new AudioAppInfo("app-a", "Music", "Music", 10, false);
        var appB = new AudioAppInfo("app-b", "Podcasts", "Podcasts", 11, true);
        (MainWindow window, MainWindowViewModel vm, VmHarness harness) = ShowWindowWithDevices(
            [],
            new AppSettings
            {
                ConsentAcknowledged = true,
                DefaultScope = CaptureScope.Application,
                DefaultApplicationId = "app-b",
            });
        harness.Backend.AppsOverride = [appA, appB];
        try
        {
            await vm.InitializeAsync();
            vm.IsScopeApplicationSelected = true;
            await WaitWithUiAsync(() => !vm.IsLoadingApps && vm.Apps.Count == 2 && vm.SelectedApp?.Id == "app-b", "initial app list");
            await vm.RefreshAppsAsync();
            await PumpUiAsync();
            ComboBox combo = window.GetVisualDescendants().OfType<ComboBox>()
                .First(c => c.IsEffectivelyVisible && ReferenceEquals(c.ItemsSource, vm.Apps));
            object chosen = vm.SelectedApp!;
            Assert.Contains("Podcasts", VisibleComboText(combo));
            Assert.DoesNotContain("Not playing audio right now", VisibleComboText(combo));

            harness.Backend.AppsOverride = [new AudioAppInfo("app-a", "Music", "Music", 10, false)];
            harness.Backend.RaiseAppsChanged();
            await WaitWithUiAsync(() => !vm.IsLoadingApps && VisibleComboText(combo).Contains("Not playing audio right now"), "chosen app to show as not playing");
            Assert.Same(chosen, vm.SelectedApp);
            Assert.Same(chosen, vm.Apps.Single(a => a.Id == "app-b"));
            Assert.Contains("Podcasts", VisibleComboText(combo));
            Assert.DoesNotContain("Choose an app", VisibleComboText(combo));

            for (int i = 0; i < 3; i++)
            {
                await vm.RefreshAppsAsync();
                await PumpUiAsync();
                Assert.Same(chosen, vm.SelectedApp);
                Assert.Same(chosen, vm.Apps.Single(a => a.Id == "app-b"));
                Assert.Contains("Podcasts", VisibleComboText(combo));
                Assert.Contains("Not playing audio right now", VisibleComboText(combo));
            }

            harness.Backend.AppsOverride =
            [
                new AudioAppInfo("app-a", "Music", "Music", 10, false),
                new AudioAppInfo("app-b", "Podcasts", "Podcasts", 11, true),
            ];
            harness.Backend.RaiseAppsChanged();
            await WaitWithUiAsync(() => !vm.IsLoadingApps && !VisibleComboText(combo).Contains("Not playing audio right now"), "chosen app to play again");
            Assert.Same(chosen, vm.SelectedApp);
            Assert.Same(chosen, vm.Apps.Single(a => a.Id == "app-b"));
            Assert.Contains("Podcasts", VisibleComboText(combo));
            Assert.DoesNotContain("Not playing audio right now", VisibleComboText(combo));
        }
        finally
        {
            window.Close();
            await harness.DisposeAsync();
        }
    }

    [AvaloniaFact]
    public async Task AppBox_ChosenAppAlone_StopsWhileIdle_BoxNeverEmpty_ThenPlaysAgain()
    {
        var appB = new AudioAppInfo("app-b", "Podcasts", "Podcasts", 11, true);
        (MainWindow window, MainWindowViewModel vm, VmHarness harness) = ShowWindowWithDevices(
            [],
            new AppSettings
            {
                ConsentAcknowledged = true,
                DefaultScope = CaptureScope.Application,
                DefaultApplicationId = "app-b",
            });
        harness.Backend.AppsOverride = [appB];
        try
        {
            await vm.InitializeAsync();
            vm.IsScopeApplicationSelected = true;
            await WaitWithUiAsync(() => !vm.IsLoadingApps && vm.Apps.Count == 1 && vm.SelectedApp?.Id == "app-b", "initial app list");
            await vm.RefreshAppsAsync();
            await PumpUiAsync();
            ComboBox combo = window.GetVisualDescendants().OfType<ComboBox>()
                .First(c => c.IsEffectivelyVisible && ReferenceEquals(c.ItemsSource, vm.Apps));
            object chosen = vm.SelectedApp!;
            Assert.Contains("Podcasts", VisibleComboText(combo));

            harness.Backend.AppsOverride = [];
            harness.Backend.RaiseAppsChanged();
            await WaitWithUiAsync(() => !vm.IsLoadingApps && vm.Apps.Count == 1 && VisibleComboText(combo).Contains("Not playing audio right now"), "chosen app kept while idle");
            Assert.Same(chosen, vm.SelectedApp);
            Assert.Same(chosen, vm.Apps[0]);
            Assert.Contains("Podcasts", VisibleComboText(combo));
            Assert.DoesNotContain("Choose an app", VisibleComboText(combo));

            await vm.RefreshAppsAsync();
            await PumpUiAsync();
            Assert.Same(chosen, vm.SelectedApp);
            Assert.Single(vm.Apps);
            Assert.Same(chosen, vm.Apps[0]);
            Assert.Contains("Not playing audio right now", VisibleComboText(combo));

            harness.Backend.AppsOverride = [new AudioAppInfo("app-b", "Podcasts", "Podcasts", 11, true)];
            harness.Backend.RaiseAppsChanged();
            await WaitWithUiAsync(() => !vm.IsLoadingApps && !VisibleComboText(combo).Contains("Not playing audio right now"), "chosen app to play again");
            Assert.Same(chosen, vm.SelectedApp);
            Assert.Single(vm.Apps);
            Assert.Same(chosen, vm.Apps[0]);
            Assert.Contains("Podcasts", VisibleComboText(combo));
        }
        finally
        {
            window.Close();
            await harness.DisposeAsync();
        }
    }

    [AvaloniaFact]
    public async Task MicrophoneBox_RenamedMicrophone_ShowsItsNewName()
    {
        var microphoneA = new AudioDeviceInfo("mic-a", "Built-in Microphone", true, true);
        var microphoneB = new AudioDeviceInfo("mic-b", "USB Microphone", false, false);
        (MainWindow window, MainWindowViewModel vm, VmHarness harness) = ShowWindowWithDevices(
            [microphoneA, microphoneB],
            new AppSettings { ConsentAcknowledged = true, DefaultMicrophoneId = "mic-b" });
        try
        {
            await vm.InitializeAsync();
            await WaitWithUiAsync(() => !vm.IsLoadingMicrophones && vm.Microphones.Count == 2 && vm.SelectedMicrophone?.Id == "mic-b", "initial microphone list");
            await PumpUiAsync();
            ComboBox combo = window.GetVisualDescendants().OfType<ComboBox>()
                .First(c => c.IsEffectivelyVisible && ReferenceEquals(c.ItemsSource, vm.Microphones));
            MicrophoneChoice chosen = vm.SelectedMicrophone!;
            Assert.Contains("USB Microphone", VisibleComboText(combo));

            harness.Backend.MicrophonesOverride =
            [
                microphoneA,
                new AudioDeviceInfo("mic-b", "Blue Yeti", false, false),
            ];
            harness.Backend.RaiseDevicesChanged();
            await WaitWithUiAsync(() => VisibleComboText(combo).Contains("Blue Yeti"), "renamed microphone");
            Assert.Same(chosen, vm.SelectedMicrophone);
            Assert.Same(chosen, vm.Microphones.Single(m => m.Id == "mic-b"));
            Assert.Equal("Blue Yeti", chosen.Name);
            Assert.Contains("Blue Yeti", VisibleComboText(combo));
            Assert.DoesNotContain("USB Microphone", VisibleComboText(combo));
        }
        finally
        {
            window.Close();
            await harness.DisposeAsync();
        }
    }

    [AvaloniaFact]
    public async Task MissingChosenMicrophone_FallsBackToDefault_KeepsSavedChoice_AndReturnsWhenBack()
    {
        var microphoneA = new AudioDeviceInfo("mic-a", "Built-in Microphone", true, true);
        var microphoneB = new AudioDeviceInfo("mic-b", "USB Microphone", false, false);
        (MainWindow window, MainWindowViewModel vm, VmHarness harness) = ShowWindowWithDevices(
            [microphoneA, microphoneB],
            new AppSettings { ConsentAcknowledged = true, DefaultMicrophoneId = "mic-b" });
        try
        {
            await vm.InitializeAsync();
            Dispatcher.UIThread.RunJobs();
            Assert.Equal("mic-b", vm.SelectedMicrophone?.Id);

            harness.Backend.MicrophonesOverride = [microphoneA];
            harness.Backend.RaiseDevicesChanged();
            Dispatcher.UIThread.RunJobs();
            Dispatcher.UIThread.RunJobs();

            Assert.Equal("mic-a", vm.SelectedMicrophone?.Id);
            Assert.Equal("mic-b", harness.Settings.Stored.DefaultMicrophoneId);

            harness.Backend.MicrophonesOverride = [microphoneA, microphoneB];
            harness.Backend.RaiseDevicesChanged();
            Dispatcher.UIThread.RunJobs();
            Dispatcher.UIThread.RunJobs();

            Assert.Equal("mic-b", vm.SelectedMicrophone?.Id);
            Assert.Equal("mic-b", harness.Settings.Stored.DefaultMicrophoneId);
        }
        finally
        {
            window.Close();
            harness.DisposeAsync().AsTask().GetAwaiter().GetResult();
        }
    }

    [AvaloniaFact]
    public async Task MicrophoneBox_KeepsChosenMicrophone_WhileItLeavesAndReturnsDuringRecording_AndFallsBackWhenIdle()
    {
        var microphoneA = new AudioDeviceInfo("mic-a", "Built-in Microphone", true, true);
        var microphoneB = new AudioDeviceInfo("mic-b", "USB Microphone", false, false);
        (MainWindow window, MainWindowViewModel vm, VmHarness harness) = ShowWindowWithDevices(
            [microphoneA, microphoneB],
            new AppSettings
            {
                ConsentAcknowledged = true,
                DefaultMicrophoneId = "mic-b",
                MicrophoneEnabled = true,
                SpeakerCaptureMode = SpeakerCaptureMode.SystemAudio,
            });
        try
        {
            await vm.InitializeAsync();
            Dispatcher.UIThread.RunJobs();
            ComboBox combo = window.GetVisualDescendants().OfType<ComboBox>()
                .First(c => c.IsEffectivelyVisible && ReferenceEquals(c.ItemsSource, vm.Microphones));
            Assert.Contains("USB Microphone", VisibleComboText(combo));

            await vm.StartCommand.ExecuteAsync(null);
            await WaitWithUiAsync(() => vm.IsActive, "recording to start");
            MicrophoneChoice chosen = vm.SelectedMicrophone!;
            Assert.Equal("mic-b", chosen.Id);

            harness.Backend.MicrophonesOverride = [microphoneA];
            harness.Backend.RaiseDevicesChanged();
            await PumpUiAsync();
            Assert.Equal("mic-b", vm.SelectedMicrophone?.Id);
            Assert.Same(chosen, vm.SelectedMicrophone);
            Assert.Contains("USB Microphone", VisibleComboText(combo));

            harness.Backend.MicrophonesOverride = [microphoneA, microphoneB];
            harness.Backend.RaiseDevicesChanged();
            await PumpUiAsync();
            Assert.Equal("mic-b", vm.SelectedMicrophone?.Id);
            Assert.Same(chosen, vm.SelectedMicrophone);
            Assert.Contains("USB Microphone", VisibleComboText(combo));

            await vm.StopCommand.ExecuteAsync(null);
            await WaitWithUiAsync(() => !vm.IsActive, "recording to stop");

            harness.Backend.MicrophonesOverride = [microphoneA];
            harness.Backend.RaiseDevicesChanged();
            await PumpUiAsync();
            Assert.Equal("mic-a", vm.SelectedMicrophone?.Id);
            Assert.Contains("Built-in Microphone", VisibleComboText(combo));

            harness.Backend.MicrophonesOverride = [microphoneA, microphoneB];
            harness.Backend.RaiseDevicesChanged();
            await PumpUiAsync();
            Assert.Equal("mic-b", vm.SelectedMicrophone?.Id);
            Assert.Contains("USB Microphone", VisibleComboText(combo));
        }
        finally
        {
            window.Close();
            harness.DisposeAsync().AsTask().GetAwaiter().GetResult();
        }
    }

    [AvaloniaFact]
    public async Task AppBox_KeepsChosenApp_WhenItStopsPlayingDuringRecording_AndBackAfterwards()
    {
        var appA = new AudioAppInfo("app-a", "Music", "Music", 10, false);
        var appB = new AudioAppInfo("app-b", "Podcasts", "Podcasts", 11, true);
        (MainWindow window, MainWindowViewModel vm, VmHarness harness) = ShowWindowWithDevices(
            [],
            new AppSettings
            {
                ConsentAcknowledged = true,
                DefaultScope = CaptureScope.Application,
                DefaultApplicationId = "app-b",
            });
        harness.Backend.AppsOverride = [appA, appB];
        try
        {
            await vm.InitializeAsync();
            vm.IsScopeApplicationSelected = true;
            await vm.RefreshAppsAsync();
            Dispatcher.UIThread.RunJobs();
            ComboBox combo = window.GetVisualDescendants().OfType<ComboBox>()
                .First(c => c.IsEffectivelyVisible && ReferenceEquals(c.ItemsSource, vm.Apps));
            AppChoice chosen = vm.SelectedApp!;
            Assert.Contains("Podcasts", VisibleComboText(combo));

            await vm.StartCommand.ExecuteAsync(null);
            await WaitWithUiAsync(() => vm.IsActive, "recording to start");
            Assert.Equal("app-b", vm.SelectedApp?.Id);

            harness.Backend.AppsOverride = [appA];
            harness.Backend.RaiseAppsChanged();
            await PumpUiAsync();
            Assert.Equal("app-b", vm.SelectedApp?.Id);
            Assert.Same(chosen, vm.SelectedApp);
            Assert.Same(chosen, vm.Apps.Single(a => a.Id == "app-b"));
            Assert.Contains("Podcasts", VisibleComboText(combo));

            harness.Backend.AppsOverride = [new AudioAppInfo("app-a", "Music", "Music", 10, false), new AudioAppInfo("app-b", "Podcasts", "Podcasts", 11, true)];
            harness.Backend.RaiseAppsChanged();
            await PumpUiAsync();
            Assert.Equal("app-b", vm.SelectedApp?.Id);
            Assert.Same(chosen, vm.Apps.Single(a => a.Id == "app-b"));
            Assert.Contains("Podcasts", VisibleComboText(combo));

            await vm.StopCommand.ExecuteAsync(null);
            await WaitWithUiAsync(() => !vm.IsActive, "recording to stop");
        }
        finally
        {
            window.Close();
            harness.DisposeAsync().AsTask().GetAwaiter().GetResult();
        }
    }

    [AvaloniaFact]
    public async Task UnpluggedSavedAirPods_FallbackIsTheFreshDefaultMicrophone_InBoxAndInRequest()
    {
        var other = new AudioDeviceInfo("mic-other", "Studio Microphone", false, true);
        var builtIn = new AudioDeviceInfo("mic-builtin", "Built-in Microphone", false, true);
        var airPods = new AudioDeviceInfo("mic-airpods", "Tay Zar's AirPods Pro", true, true);
        (MainWindow window, MainWindowViewModel vm, VmHarness harness) = ShowWindowWithDevices(
            [other, builtIn, airPods],
            new AppSettings
            {
                ConsentAcknowledged = true,
                DefaultMicrophoneId = "mic-airpods",
                MicrophoneEnabled = true,
                SpeakerCaptureMode = SpeakerCaptureMode.Microphone,
                Format = RecordingFormat.Wav,
                OutputMode = OutputMode.Separate,
            });
        try
        {
            await vm.InitializeAsync();
            Dispatcher.UIThread.RunJobs();
            ComboBox combo = window.GetVisualDescendants().OfType<ComboBox>()
                .First(c => c.IsEffectivelyVisible && ReferenceEquals(c.ItemsSource, vm.Microphones));
            Assert.Contains("Tay Zar's AirPods Pro", VisibleComboText(combo));

            harness.Backend.MicrophonesOverride = [other, new AudioDeviceInfo("mic-builtin", "Built-in Microphone", true, true)];
            harness.Backend.RaiseDevicesChanged();
            await PumpUiAsync();

            Assert.Equal("mic-builtin", vm.SelectedMicrophone?.Id);
            Assert.Equal("Built-in Microphone", vm.SelectedMicrophone?.Name);
            Assert.True(vm.Microphones.Single(m => m.Id == "mic-builtin").IsDefault);
            Assert.False(vm.Microphones.Single(m => m.Id == "mic-other").IsDefault);
            Assert.Contains("Built-in Microphone", VisibleComboText(combo));
            Assert.DoesNotContain("System default microphone", VisibleComboText(combo));
            RecordingSourceRequest micSource = RecordingRequestOf(vm).Sources.Single(s => s.Kind == RecordingSourceKind.Microphone);
            Assert.Equal("mic-builtin", micSource.MicrophoneDeviceId);
            Assert.Equal("Built-in Microphone", micSource.MicrophoneName);

            object selectedItem = vm.SelectedMicrophone!;
            harness.Backend.MicrophonesOverride = [other, new AudioDeviceInfo("mic-builtin", "Renamed Built-in", true, true)];
            harness.Backend.RaiseDevicesChanged();
            await PumpUiAsync();
            Assert.Same(selectedItem, vm.SelectedMicrophone);
            Assert.Equal("Renamed Built-in", vm.SelectedMicrophone?.Name);
            Assert.Contains("Renamed Built-in", VisibleComboText(combo));

            await vm.StartCommand.ExecuteAsync(null);
            await WaitWithUiAsync(() => vm.IsActive, "recording to start");
            await vm.StopCommand.ExecuteAsync(null);
            await WaitWithUiAsync(() => !vm.IsActive, "recording to stop");
        }
        finally
        {
            window.Close();
            await harness.DisposeAsync();
        }
    }

    [AvaloniaFact]
    public async Task DefaultMicrophoneChange_WhenChosenLeaves_AndNeitherIsSaved_UsesTheNewDefault()
    {
        var micA = new AudioDeviceInfo("mic-a", "Microphone A", true, true);
        var micB = new AudioDeviceInfo("mic-b", "Microphone B", false, true);
        var micC = new AudioDeviceInfo("mic-c", "Microphone C", false, true);
        (MainWindow window, MainWindowViewModel vm, VmHarness harness) = ShowWindowWithDevices(
            [micA, micB, micC],
            new AppSettings
            {
                ConsentAcknowledged = true,
                MicrophoneEnabled = true,
                SpeakerCaptureMode = SpeakerCaptureMode.Microphone,
                Format = RecordingFormat.Wav,
                OutputMode = OutputMode.Separate,
            });
        try
        {
            await vm.InitializeAsync();
            Dispatcher.UIThread.RunJobs();
            ComboBox combo = window.GetVisualDescendants().OfType<ComboBox>()
                .First(c => c.IsEffectivelyVisible && ReferenceEquals(c.ItemsSource, vm.Microphones));
            Assert.Equal("mic-a", vm.SelectedMicrophone?.Id);
            Assert.Contains("Microphone A", VisibleComboText(combo));

            harness.Backend.MicrophonesOverride = [new AudioDeviceInfo("mic-c", "Microphone C", false, true), new AudioDeviceInfo("mic-b", "Microphone B", true, true)];
            harness.Backend.RaiseDevicesChanged();
            await PumpUiAsync();

            Assert.Equal("mic-b", vm.SelectedMicrophone?.Id);
            Assert.Contains("Microphone B", VisibleComboText(combo));
            Assert.Equal("mic-b", RecordingRequestOf(vm).Sources.Single(s => s.Kind == RecordingSourceKind.Microphone).MicrophoneDeviceId);
            Assert.Null(harness.Settings.Stored.DefaultMicrophoneId);
        }
        finally
        {
            window.Close();
            await harness.DisposeAsync();
        }
    }

    private static RecordingRequest RecordingRequestOf(MainWindowViewModel vm)
    {
        MethodInfo method = typeof(MainWindowViewModel).GetMethod("BuildRequest", BindingFlags.Instance | BindingFlags.NonPublic)
            ?? throw new InvalidOperationException("BuildRequest not found");
        return (RecordingRequest)method.Invoke(vm, null)!;
    }

    [AvaloniaFact]
    public async Task ConverterPage_ShowsQualityNoteAndHeading_AsVisibleText()
    {
        string folder = Path.Combine(Path.GetTempPath(), "sar-ui-conv-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        try
        {
            string mp3 = Path.Combine(folder, "music.mp3");
            File.WriteAllText(mp3, "audio");
            (MainWindow window, MainWindowViewModel vm, VmHarness harness) = ShowWindowWithDevices(
                [],
                new AppSettings { ConsentAcknowledged = true });
            try
            {
                await vm.InitializeAsync();
                vm.OpenConverterWithFiles([mp3]);
                vm.Converter.SelectedTargetFormat = vm.Converter.TargetFormatChoices.Single(c => c.Value == RecordingFormat.Wav);
                Dispatcher.UIThread.RunJobs();

                Assert.True(HasVisibleText(window, "Convert recordings to WAV, MP3 or Opus"));
                Assert.True(HasVisibleText(window, "Converting MP3 or Opus to WAV does not restore lost quality. The file only gets larger."));

                vm.Converter.SelectedTargetFormat = vm.Converter.TargetFormatChoices.Single(c => c.Value == RecordingFormat.Opus);
                Dispatcher.UIThread.RunJobs();

                Assert.False(HasVisibleText(window, "Converting MP3 or Opus to WAV does not restore lost quality. The file only gets larger."));
                Assert.True(HasVisibleText(window, "Converting a compressed file again lowers the quality a little."));
            }
            finally
            {
                window.Close();
                await harness.DisposeAsync();
            }
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    private static bool HasVisibleText(Window window, string text) =>
        window.GetVisualDescendants().OfType<TextBlock>().Any(t => t.IsEffectivelyVisible && t.Text?.Contains(text, StringComparison.Ordinal) == true);

    private static string VisibleComboText(ComboBox combo)
    {
        Dispatcher.UIThread.RunJobs();
        return string.Join(" ", combo.GetVisualDescendants().OfType<TextBlock>()
            .Where(t => t.IsEffectivelyVisible && !string.IsNullOrWhiteSpace(t.Text))
            .Select(t => t.Text!.Trim()));
    }

    private static async Task PumpUiAsync(int rounds = 6)
    {
        for (int i = 0; i < rounds; i++)
        {
            Dispatcher.UIThread.RunJobs();
            await Task.Delay(15);
        }
        Dispatcher.UIThread.RunJobs();
    }

    private static async Task WaitWithUiAsync(Func<bool> condition, string what)
    {
        for (int i = 0; i < 400 && !condition(); i++)
        {
            Dispatcher.UIThread.RunJobs();
            await Task.Delay(10);
        }
        Dispatcher.UIThread.RunJobs();
        Assert.True(condition(), $"Timed out waiting for {what}");
    }
}
