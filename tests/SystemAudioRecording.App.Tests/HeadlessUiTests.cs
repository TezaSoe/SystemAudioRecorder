using System.IO;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Avalonia.VisualTree;
using SystemAudioRecording.App.Services;
using SystemAudioRecording.App.ViewModels;
using SystemAudioRecording.Core.Audio;
using SystemAudioRecording.Core.Models;
using SystemAudioRecording.Core.Settings;
using Xunit;

[assembly: AvaloniaTestApplication(typeof(SystemAudioRecording.App.Tests.HeadlessTestAppBuilder))]

namespace SystemAudioRecording.App.Tests;

public static class HeadlessTestAppBuilder
{
    public static AppBuilder BuildAvaloniaApp() =>
        AppBuilder.Configure<SystemAudioRecording.App.App>()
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
            combo.SelectedItem = microphoneB;
            Dispatcher.UIThread.RunJobs();
            Assert.Equal("mic-b", vm.SelectedMicrophone?.Id);
            Assert.Equal("mic-b", harness.Settings.Stored.DefaultMicrophoneId);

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
            combo.SelectedItem = appA;
            Dispatcher.UIThread.RunJobs();
            Assert.Equal("app-a", vm.SelectedApp?.Id);
            Assert.Equal("app-a", harness.Settings.Stored.DefaultApplicationId);

            harness.Backend.RaiseAppsChanged();
            Dispatcher.UIThread.RunJobs();
            Dispatcher.UIThread.RunJobs();

            Assert.Equal("app-a", vm.SelectedApp?.Id);
            Assert.Equal("app-a", harness.Settings.Stored.DefaultApplicationId);
        }
        finally
        {
            window.Close();
            harness.DisposeAsync().AsTask().GetAwaiter().GetResult();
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
}
