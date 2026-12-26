using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using SystemAudioRecorder.App.Services;
using SystemAudioRecorder.App.ViewModels;
using TezaSoe.SystemAudioRecording.Core.Audio;
using TezaSoe.SystemAudioRecording.Core.Models;
using TezaSoe.SystemAudioRecording.Core.Recording;
using TezaSoe.SystemAudioRecording.Core.Settings;
using Xunit;

namespace SystemAudioRecorder.App.Tests;

public class WindowLifecycleTests
{
    private static MainWindowViewModel CreateViewModel(VmHarness harness, ITrayIndicator? tray) =>
        new(harness.Backend, harness.Settings, harness.Shell, harness.Probe, new AvaloniaUiDispatcher(), harness.Engine, tray);

    private static async Task StartRecordingAsync(MainWindowViewModel vm)
    {
        await vm.StartCommand.ExecuteAsync(null);
        await Wait.UntilAsync(() => vm.State == RecordingState.Recording, what: "recording to start");
    }

    private static (MainWindow Window, MainWindowViewModel Vm, AppWindowController Controller) Open(
        VmHarness harness,
        ITrayIndicator? tray)
    {
        MainWindowViewModel vm = CreateViewModel(harness, tray);
        var window = new MainWindow(vm);
        var controller = new AppWindowController(window, vm);
        window.Show();
        Dispatcher.UIThread.RunJobs();
        return (window, vm, controller);
    }

    private static AppSettings Settings() => new()
    {
        ConsentAcknowledged = true,
        Format = RecordingFormat.Wav,
        OutputMode = OutputMode.Separate,
        MicrophoneEnabled = true,
        SpeakerCaptureMode = SpeakerCaptureMode.SystemAudio,
    };

    [AvaloniaFact]
    public async Task CloseWhileRecording_WithTray_HidesWindow()
    {
        var tray = new FakeTrayIndicator();
        await using var harness = new VmHarness(settings: new InMemorySettingsService(Settings()));
        (MainWindow window, MainWindowViewModel vm, AppWindowController controller) = Open(harness, tray);
        try
        {
            await StartRecordingAsync(vm);
            window.Close();
            Dispatcher.UIThread.RunJobs();

            Assert.False(window.IsVisible);
            Assert.False(vm.IsWindowVisible);
            Assert.True(vm.IsActive);
            await vm.StopAsync();
        }
        finally
        {
            controller.Dispose();
            window.Close();
        }
    }

    [AvaloniaFact]
    public async Task CloseWhileRecording_WithoutTray_KeepsWindowVisibleWithMessage()
    {
        var tray = new FakeTrayIndicator { IsAvailable = false };
        await using var harness = new VmHarness(settings: new InMemorySettingsService(Settings()));
        (MainWindow window, MainWindowViewModel vm, AppWindowController controller) = Open(harness, tray);
        try
        {
            await StartRecordingAsync(vm);
            window.Close();
            Dispatcher.UIThread.RunJobs();

            Assert.True(window.IsVisible);
            Assert.NotNull(vm.TrayUnavailableMessage);
            await vm.StopAsync();
        }
        finally
        {
            controller.Dispose();
            window.Close();
        }
    }

    [AvaloniaFact]
    public async Task RecordingEndsByItselfWhileHidden_ShowsWindowWithMessage()
    {
        var tray = new FakeTrayIndicator();
        await using var harness = new VmHarness(settings: new InMemorySettingsService(Settings()));
        (MainWindow window, MainWindowViewModel vm, AppWindowController controller) = Open(harness, tray);
        try
        {
            await StartRecordingAsync(vm);
            window.Close();
            Dispatcher.UIThread.RunJobs();
            Assert.False(window.IsVisible);

            FakeAudioSource system = harness.Backend.CreatedSources.First(s => s.Kind == RecordingSourceKind.System);
            system.SimulateFault(
                FaultKind.AppExited,
                "The chosen app exited. The recording was stopped cleanly and the file was kept.",
                terminal: true);

            await Wait.UntilAsync(
                () => !vm.IsActive && vm.State is RecordingState.Completed or RecordingState.Faulted,
                what: "recording to end by itself");
            Dispatcher.UIThread.RunJobs();

            Assert.True(window.IsVisible);
            Assert.NotNull(vm.ResilienceMessage);
            Assert.Contains("exited", vm.ResilienceMessage, StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            controller.Dispose();
            window.Close();
        }
    }

    [AvaloniaFact]
    public async Task ReopenWhileHiddenAndRecording_ShowsWindowAndKeepsRecording()
    {
        var tray = new FakeTrayIndicator();
        await using var harness = new VmHarness(settings: new InMemorySettingsService(Settings()));
        (MainWindow window, MainWindowViewModel vm, AppWindowController controller) = Open(harness, tray);
        try
        {
            await StartRecordingAsync(vm);
            window.Close();
            Dispatcher.UIThread.RunJobs();
            Assert.False(window.IsVisible);

            controller.HandleActivation(ActivationKind.OpenUri);
            Dispatcher.UIThread.RunJobs();
            Assert.False(window.IsVisible);

            controller.HandleActivation(ActivationKind.Reopen);
            Dispatcher.UIThread.RunJobs();

            Assert.True(window.IsVisible);
            Assert.Equal(RecordingState.Recording, vm.State);
            Assert.True(vm.IsActive);
            await vm.StopAsync();
        }
        finally
        {
            controller.Dispose();
            window.Close();
        }
    }

    [AvaloniaFact]
    public async Task TrayFailureWhileWindowHidden_ShowsWindow()
    {
        var tray = new FakeTrayIndicator();
        await using var harness = new VmHarness(settings: new InMemorySettingsService(Settings()));
        (MainWindow window, MainWindowViewModel vm, AppWindowController controller) = Open(harness, tray);
        try
        {
            await StartRecordingAsync(vm);
            window.Close();
            Dispatcher.UIThread.RunJobs();
            Assert.False(window.IsVisible);

            tray.FailUpdate = true;
            await vm.PauseCommand.ExecuteAsync(null);
            await Wait.UntilAsync(() => vm.State == RecordingState.Paused, what: "recording to pause");
            Dispatcher.UIThread.RunJobs();
            Assert.True(window.IsVisible);
            Assert.Equal(RecordingState.Paused, vm.State);
            await vm.StopAsync();
        }
        finally
        {
            controller.Dispose();
            window.Close();
        }
    }

    [AvaloniaFact]
    public async Task StopWithVisibleWindow_DoesNotRequestExtraShow()
    {
        var tray = new FakeTrayIndicator();
        await using var harness = new VmHarness(settings: new InMemorySettingsService(Settings()));
        (MainWindow window, MainWindowViewModel vm, AppWindowController controller) = Open(harness, tray);
        try
        {
            await StartRecordingAsync(vm);
            int shows = 0;
            vm.ShowMainWindowRequested += () => shows++;

            await vm.StopAsync();
            await Wait.UntilAsync(() => vm.State == RecordingState.Completed, what: "recording to be saved");
            Dispatcher.UIThread.RunJobs();

            Assert.Equal(0, shows);
            Assert.True(window.IsVisible);
        }
        finally
        {
            controller.Dispose();
            window.Close();
        }
    }

    [AvaloniaFact]
    public async Task CloseWhileIdle_ClosesWindowWithoutShowRequest()
    {
        await using var harness = new VmHarness(settings: new InMemorySettingsService(Settings()));
        (MainWindow window, MainWindowViewModel vm, AppWindowController controller) = Open(harness, new FakeTrayIndicator());
        int shows = 0;
        vm.ShowMainWindowRequested += () => shows++;
        try
        {
            Exception? error = Record.Exception(() => window.Close());
            Dispatcher.UIThread.RunJobs();

            Assert.Null(error);
            Assert.False(window.IsVisible);
            Assert.Equal(0, shows);
            Assert.False(vm.IsWindowVisible);
        }
        finally
        {
            controller.Dispose();
            if (window.IsVisible)
                window.Close();
        }
    }

    [AvaloniaFact]
    public async Task CloseAfterFinishedRecording_ClosesWindowWithoutShowRequest()
    {
        await using var harness = new VmHarness(settings: new InMemorySettingsService(Settings()));
        (MainWindow window, MainWindowViewModel vm, AppWindowController controller) = Open(harness, new FakeTrayIndicator());
        try
        {
            await StartRecordingAsync(vm);
            await vm.StopAsync();
            await Wait.UntilAsync(() => vm.State == RecordingState.Completed, what: "recording to finish");
            Dispatcher.UIThread.RunJobs();
            Assert.True(window.IsVisible);

            int shows = 0;
            vm.ShowMainWindowRequested += () => shows++;
            Exception? error = Record.Exception(() => window.Close());
            Dispatcher.UIThread.RunJobs();

            Assert.Null(error);
            Assert.False(window.IsVisible);
            Assert.Equal(0, shows);
            Assert.False(vm.IsWindowVisible);
        }
        finally
        {
            controller.Dispose();
            if (window.IsVisible)
                window.Close();
        }
    }

    [AvaloniaFact]
    public async Task DesktopLifetimeShutdownWhileIdle_ClosesWindowWithoutShowRequest()
    {
        await using var harness = new VmHarness(settings: new InMemorySettingsService(Settings()));
        using var lifetime = new ClassicDesktopStyleApplicationLifetime();
        Type setup = typeof(ClassicDesktopStyleApplicationLifetime).GetInterfaces().Single(i => i.Name == "ISetupApplicationLifetime");
        setup.GetMethod("BeforeAppInit")!.Invoke(lifetime, null);
        setup.GetMethod("AfterAppInit")!.Invoke(lifetime, null);
        (MainWindow window, MainWindowViewModel vm, AppWindowController controller) = Open(harness, new FakeTrayIndicator());
        lifetime.MainWindow = window;
        int shows = 0;
        vm.ShowMainWindowRequested += () => shows++;
        try
        {
            Exception? error = Record.Exception(() =>
            {
                lifetime.Shutdown();
                Dispatcher.UIThread.RunJobs();
            });

            Assert.Null(error);
            Assert.False(window.IsVisible);
            Assert.Equal(0, shows);
            Assert.False(vm.IsWindowVisible);
        }
        finally
        {
            controller.Dispose();
            if (window.IsVisible)
                window.Close();
        }
    }

    [AvaloniaFact]
    public async Task ShowMainWindow_OnLinux_RaisesWithTopmostThenRestores()
    {
        var tray = new FakeTrayIndicator();
        await using var harness = new VmHarness(settings: new InMemorySettingsService(Settings()));
        (MainWindow window, MainWindowViewModel vm, AppWindowController controller) = Open(harness, tray);
        try
        {
            Assert.False(window.Topmost);
            controller.ShowMainWindow();
            Dispatcher.UIThread.RunJobs();
            if (OperatingSystem.IsLinux())
            {
                Assert.True(window.Topmost);
                await Wait.UntilAsync(() => !window.Topmost, what: "topmost reset after raising");
            }
            Assert.False(window.Topmost);

            controller.ShowMainWindow();
            controller.ShowMainWindow();
            Dispatcher.UIThread.RunJobs();
            if (OperatingSystem.IsLinux())
                Assert.True(window.Topmost);
            await Wait.UntilAsync(() => !window.Topmost, what: "topmost reset after repeated raise");
            controller.Dispose();
        }
        finally
        {
            if (window.IsVisible)
                window.Close();
        }
    }

    [AvaloniaFact]
    public async Task ShowMainWindow_OnLinux_HiddenWindowDoesNotStayTopmost()
    {
        var tray = new FakeTrayIndicator();
        await using var harness = new VmHarness(settings: new InMemorySettingsService(Settings()));
        (MainWindow window, MainWindowViewModel vm, AppWindowController controller) = Open(harness, tray);
        try
        {
            controller.ShowMainWindow();
            Dispatcher.UIThread.RunJobs();
            if (!OperatingSystem.IsLinux())
                return;
            Assert.True(window.Topmost);
            window.Hide();
            Dispatcher.UIThread.RunJobs();
            Assert.False(window.Topmost);
            await Task.Delay(250);
            Assert.False(window.Topmost);
        }
        finally
        {
            controller.Dispose();
            if (window.IsVisible)
                window.Close();
        }
    }

    [AvaloniaFact]
    public async Task Reopen_RestoresMinimizedWindow()
    {
        var tray = new FakeTrayIndicator();
        await using var harness = new VmHarness(settings: new InMemorySettingsService(Settings()));
        (MainWindow window, MainWindowViewModel vm, AppWindowController controller) = Open(harness, tray);
        try
        {
            await StartRecordingAsync(vm);
            window.WindowState = WindowState.Minimized;
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(WindowState.Minimized, window.WindowState);

            controller.HandleActivation(ActivationKind.Reopen);
            Dispatcher.UIThread.RunJobs();

            Assert.Equal(WindowState.Normal, window.WindowState);
            Assert.True(window.IsVisible);
            Assert.Equal(RecordingState.Recording, vm.State);
            await vm.StopAsync();
        }
        finally
        {
            controller.Dispose();
            window.Close();
        }
    }
}
