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
            Assert.Equal("System Audio Recording", window.Title);
            window.Width = 680;
            window.Height = 560;
            Dispatcher.UIThread.RunJobs();
            var narrowFrame = window.CaptureRenderedFrame();
            Assert.NotNull(narrowFrame);
            Assert.Equal(680, window.ClientSize.Width);

            List<string> texts = window.GetVisualDescendants().OfType<TextBlock>()
                .Select(t => t.Text ?? string.Empty)
                .ToList();
            Assert.Contains("System Audio Recording", texts);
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
}
