using System.Reflection;
using Avalonia.Controls;
using SystemAudioRecorder.App.Services;
using SystemAudioRecorder.App.ViewModels;
using TezaSoe.SystemAudioRecording.Core.Audio;
using TezaSoe.SystemAudioRecording.Core.Conversion;
using TezaSoe.SystemAudioRecording.Core.Models;
using TezaSoe.SystemAudioRecording.Core.Recording;
using TezaSoe.SystemAudioRecording.Core.Settings;
using Xunit;

namespace SystemAudioRecorder.App.Tests;

public class TrayMenuTests
{
    private static AppSettings Settings(RecordingFormat format = RecordingFormat.Wav) => new()
    {
        ConsentAcknowledged = true,
        Format = format,
        OutputMode = OutputMode.Separate,
        MicrophoneEnabled = true,
        SpeakerCaptureMode = SpeakerCaptureMode.SystemAudio,
    };

    private static async Task StartAsync(MainWindowViewModel vm)
    {
        await vm.InitializeAsync();
        await vm.StartCommand.ExecuteAsync(null);
        await Wait.UntilAsync(() => vm.State == RecordingState.Recording, what: "recording");
    }

    [Fact]
    public async Task TrayMenu_ChangesAtOnceWhenWindowHidesAndShows_StatusStays()
    {
        var tray = new FakeTrayIndicator();
        await using var h = new VmHarness(settings: new InMemorySettingsService(Settings()), tray: tray);
        MainWindowViewModel vm = h.ViewModel;
        await StartAsync(vm);

        Assert.Equal(["Show window", "Stop recording", "Quit"], tray.MenuItems);
        string status = tray.LastStatusText!;
        Assert.False(string.IsNullOrWhiteSpace(status));

        vm.SetWindowVisible(false);
        Assert.Equal(["Show window", "Stop and show window", "Stop and quit"], tray.MenuItems);
        Assert.False(tray.WindowVisible);
        Assert.Equal(status, tray.LastStatusText);

        vm.SetWindowVisible(true);
        Assert.Equal(["Show window", "Stop recording", "Quit"], tray.MenuItems);
        Assert.True(tray.WindowVisible);
        Assert.Equal(status, tray.LastStatusText);

        await vm.StopAsync();
        await Wait.UntilAsync(() => !vm.IsActive, what: "recording to stop");
    }

    [Fact]
    public async Task StopAndShowWindow_StopsSavesAndShowsWindow()
    {
        var tray = new FakeTrayIndicator();
        await using var h = new VmHarness(settings: new InMemorySettingsService(Settings()), tray: tray);
        MainWindowViewModel vm = h.ViewModel;
        int shows = 0;
        vm.ShowMainWindowRequested += () => shows++;
        await StartAsync(vm);
        vm.SetWindowVisible(false);
        Assert.NotNull(tray.OnStopAndShowWindow);

        tray.OnStopAndShowWindow!();
        await Wait.UntilAsync(() => !vm.IsActive && vm.State == RecordingState.Completed, what: "stop and show");

        Assert.Equal(1, shows);
        Assert.NotNull(vm.LastResult);
        Assert.True(vm.LastResult!.Succeeded);
        Assert.NotEmpty(vm.LastResult.OutputPaths);
        Assert.All(vm.LastResult.OutputPaths, path => Assert.True(File.Exists(path)));
        Assert.False(tray.IsVisible);
    }

    [Theory]
    [InlineData(RecordingFormat.Wav, ".wav", ".mp3")]
    [InlineData(RecordingFormat.Mp3, ".mp3", ".wav")]
    public async Task StopAndQuit_QuitsOnlyAfterAllFilesExist(
        RecordingFormat format,
        string finalExtension,
        string intermediateExtension)
    {
        var tray = new FakeTrayIndicator();
        await using var h = new VmHarness(settings: new InMemorySettingsService(Settings(format)), tray: tray);
        MainWindowViewModel vm = h.ViewModel;
        int quit = 0;
        int shows = 0;
        bool filesExistedWhenQuitRequested = false;
        string[] filesAtQuit = [];
        string[] intermediatesAtQuit = [];
        string pendingFolder = Path.Combine(h.Folder.Path, ".system-audio-recording", "pending");
        string[] pendingManifestsAtQuit = [];
        vm.ShowMainWindowRequested += () => shows++;
        vm.QuitRequested += () =>
        {
            filesAtQuit = Directory.GetFiles(h.Folder.Path, "*" + finalExtension);
            intermediatesAtQuit = Directory.GetFiles(h.Folder.Path, "*" + intermediateExtension);
            pendingManifestsAtQuit = Directory.Exists(pendingFolder) ? Directory.GetFiles(pendingFolder) : [];
            filesExistedWhenQuitRequested = filesAtQuit.Length == 2
                && filesAtQuit.All(f => new FileInfo(f).Length > 0)
                && intermediatesAtQuit.Length == 0
                && pendingManifestsAtQuit.Length == 0;
            Interlocked.Increment(ref quit);
        };
        await StartAsync(vm);
        vm.SetWindowVisible(false);
        Assert.NotNull(tray.OnStopAndQuit);

        tray.OnStopAndQuit!();
        await Wait.UntilAsync(() => quit == 1, what: "quit after stop");

        Assert.True(
            filesExistedWhenQuitRequested,
            $"files at quit: {string.Join(", ", filesAtQuit.Select(f => $"{Path.GetFileName(f)}={new FileInfo(f).Length}"))}; intermediates at quit: {string.Join(", ", intermediatesAtQuit.Select(Path.GetFileName))}; pending at quit: {string.Join(", ", pendingManifestsAtQuit.Select(Path.GetFileName))}; other: {string.Join(", ", Directory.GetFiles(h.Folder.Path))}");
        Assert.True(quit == 1);
        Assert.Equal(0, shows);
        Assert.False(tray.IsVisible);
        Assert.Equal(RecordingState.Completed, vm.State);
    }

    [Fact]
    public async Task StopAndQuit_Mp3_QuitIsRequestedAfterEngineCompletedAndStopReturned()
    {
        var tray = new FakeTrayIndicator();
        await using var h = new VmHarness(settings: new InMemorySettingsService(Settings(RecordingFormat.Mp3)), tray: tray);
        MainWindowViewModel vm = h.ViewModel;
        int quit = 0;
        int completedHandlersRan = 0;
        bool completedWhenQuitRequested = false;
        string pendingFolder = Path.Combine(h.Folder.Path, ".system-audio-recording", "pending");
        vm.ShowMainWindowRequested += () => { };
        vm.QuitRequested += () =>
        {
            completedWhenQuitRequested = Volatile.Read(ref completedHandlersRan) == 1;
            Interlocked.Increment(ref quit);
        };
        h.Engine.Completed += _ => Interlocked.Increment(ref completedHandlersRan);
        await StartAsync(vm);
        vm.SetWindowVisible(false);

        tray.OnStopAndQuit!();
        await Wait.UntilAsync(() => quit == 1, what: "quit after stop");

        Assert.True(
            completedWhenQuitRequested,
            "quit was requested from the engine's Completed event before later Completed handlers ran");
        Assert.False(Directory.Exists(pendingFolder) && Directory.GetFiles(pendingFolder).Length > 0);
        Assert.Empty(Directory.GetFiles(h.Folder.Path, "*.wav"));
    }

    [Fact]
    public async Task StopAndQuit_SaveFailure_DoesNotQuitAndShowsWindowWithError()
    {
        var tray = new FakeTrayIndicator();
        await using var h = new VmHarness(settings: new InMemorySettingsService(Settings()), tray: tray);
        MainWindowViewModel vm = h.ViewModel;
        int quit = 0;
        int shows = 0;
        vm.QuitRequested += () => quit++;
        vm.ShowMainWindowRequested += () => shows++;
        await StartAsync(vm);
        vm.SetWindowVisible(false);

        Directory.Delete(h.Folder.Path, recursive: true);
        File.WriteAllText(h.Folder.Path, "not a folder");
        try
        {
            tray.OnStopAndQuit!();
            await Wait.UntilAsync(() => !vm.IsActive && (shows > 0 || quit > 0), what: "failed save to end recording");

            Assert.Equal(0, quit);
            Assert.Equal(1, shows);
            Assert.True(!string.IsNullOrWhiteSpace(vm.ErrorMessage) || !string.IsNullOrWhiteSpace(vm.ResultMessage));
            Assert.True(vm.HasError || vm.HasResilienceMessage || vm.HasNotice);
        }
        finally
        {
            File.Delete(h.Folder.Path);
        }
    }

    [Fact]
    public async Task StopAndQuit_ConversionFailure_DoesNotQuitAndShowsWindowWithError()
    {
        var tray = new FakeTrayIndicator();
        using var folder = new TestFolder();
        var settingsService = new InMemorySettingsService(Settings(RecordingFormat.Mp3));
        AppSettings loaded = settingsService.Load();
        loaded.SaveFolder = folder.Path;
        settingsService.Save(loaded);
        var backend = new FakeAudioCaptureBackend();
        var shell = new RecordingShell();
        var probe = new FakeOutputDeviceProbe();
        var converter = new FakeConversionService
        {
            Handler = (request, _, _) => Task.FromResult(
                new ConversionResult(request.SourcePath, null, false, false, "MP3 encoder failed.", false)),
        };
        await using var engine = new RecordingEngine(backend, converter, silenceSeconds: 10, zeroSignalSeconds: 2);
        var vm = new MainWindowViewModel(backend, settingsService, shell, probe, new InlineDispatcher(), engine, tray);
        int quit = 0;
        int shows = 0;
        vm.QuitRequested += () => quit++;
        vm.ShowMainWindowRequested += () => shows++;
        await StartAsync(vm);
        vm.SetWindowVisible(false);

        tray.OnStopAndQuit!();
        await Wait.UntilAsync(() => !vm.IsActive && (shows > 0 || quit > 0), what: "failed conversion to end recording");

        Assert.Equal(0, quit);
        Assert.Equal(1, shows);
        Assert.True(!string.IsNullOrWhiteSpace(vm.ErrorMessage) || !string.IsNullOrWhiteSpace(vm.ResultMessage));
        Assert.False(tray.IsVisible);
    }

    [Fact]
    public async Task StopAndQuit_LowDiskStopWhileEndingByItself_DoesNotQuitAndShowsWindow()
    {
        var tray = new FakeTrayIndicator();
        using var folder = new TestFolder();
        var settingsService = new InMemorySettingsService(Settings(RecordingFormat.Mp3));
        AppSettings loaded = settingsService.Load();
        loaded.SaveFolder = folder.Path;
        settingsService.Save(loaded);
        var backend = new FakeAudioCaptureBackend();
        var shell = new RecordingShell();
        var probe = new FakeOutputDeviceProbe();
        var disk = new FakeDiskSpaceProvider();
        var conversionStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseConversion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var converter = new FakeConversionService
        {
            Handler = async (request, _, _) =>
            {
                conversionStarted.TrySetResult();
                await releaseConversion.Task;
                return new ConversionResult(request.SourcePath, null, false, false, "MP3 encoder failed.", false);
            },
        };
        await using var engine = new RecordingEngine(
            backend,
            converter,
            silenceSeconds: 10,
            zeroSignalSeconds: 2,
            diskSpace: disk,
            diskCheckInterval: TimeSpan.FromMilliseconds(20));
        var vm = new MainWindowViewModel(backend, settingsService, shell, probe, new InlineDispatcher(), engine, tray);
        int quit = 0;
        int shows = 0;
        vm.QuitRequested += () => quit++;
        vm.ShowMainWindowRequested += () => shows++;
        await StartAsync(vm);
        vm.SetWindowVisible(false);

        disk.AvailableBytes = 5L * 1024 * 1024;
        await conversionStarted.Task.WaitAsync(TimeSpan.FromSeconds(8));
        await Wait.UntilAsync(
            () => vm.ResilienceMessage is not null || vm.WarningMessage is not null,
            what: "low disk message");

        tray.OnStopAndQuit!();
        releaseConversion.TrySetResult();
        await Wait.UntilAsync(() => !vm.IsActive && (shows > 0 || quit > 0), what: "recording to finish");

        Assert.Equal(0, quit);
        Assert.True(shows >= 1);
        Assert.True(vm.HasResilienceMessage || vm.HasError || !string.IsNullOrWhiteSpace(vm.WarningMessage));
        Assert.False(tray.IsVisible);
    }

    [Fact]
    public async Task StopAndQuit_SilenceWarning_QuitsAndSavesFiles()
    {
        var tray = new FakeTrayIndicator();
        await using var h = new VmHarness(
            backend: new FakeAudioCaptureBackend(new FakeBackendOptions(Silent: true, MicrophoneIsBuiltIn: true)),
            settings: new InMemorySettingsService(Settings()),
            silenceSeconds: 0.25,
            zeroSignalSeconds: 10,
            tray: tray);
        MainWindowViewModel vm = h.ViewModel;
        int quit = 0;
        int shows = 0;
        vm.QuitRequested += () => quit++;
        vm.ShowMainWindowRequested += () => shows++;
        await StartAsync(vm);
        await Wait.UntilAsync(() => vm.WarningMessage is not null, what: "silence warning");
        vm.SetWindowVisible(false);

        tray.OnStopAndQuit!();
        await Wait.UntilAsync(() => !vm.IsActive && (quit > 0 || shows > 0), what: "stop and quit with silence warning");

        Assert.Equal(1, quit);
        Assert.Equal(0, shows);
        Assert.NotNull(vm.LastResult);
        Assert.True(vm.LastResult!.Succeeded);
        Assert.NotEmpty(vm.LastResult.OutputPaths);
        Assert.All(vm.LastResult.OutputPaths, path => Assert.True(File.Exists(path)));
        Assert.Null(vm.WarningMessage);
    }

    [Fact]
    public async Task StopAndQuit_LiveRecoveryNotice_QuitsAndSavesFiles()
    {
        var tray = new FakeTrayIndicator();
        await using var h = new VmHarness(settings: new InMemorySettingsService(Settings()), tray: tray);
        MainWindowViewModel vm = h.ViewModel;
        int quit = 0;
        int shows = 0;
        vm.QuitRequested += () => quit++;
        vm.ShowMainWindowRequested += () => shows++;
        await StartAsync(vm);
        FakeAudioSource system = h.Backend.CreatedSources.First(s => s.Kind == RecordingSourceKind.System);
        system.SimulateFault(FaultKind.DeviceChanged, "Output switched. Attempting to reconnect.", terminal: false);
        await Wait.UntilAsync(() => vm.ResilienceMessage is not null, what: "device outage");
        system.SimulateFault(FaultKind.DeviceChanged, "The output device is back. Recording continues.", terminal: false, isRecovery: true);
        await Wait.UntilAsync(
            () => vm.ResilienceMessage is null && !string.IsNullOrWhiteSpace(vm.NoticeMessage),
            what: "live recovery notice");
        Assert.Contains("Recording continues", vm.NoticeMessage);
        vm.SetWindowVisible(false);

        tray.OnStopAndQuit!();
        await Wait.UntilAsync(() => !vm.IsActive && (quit > 0 || shows > 0), what: "stop and quit with live recovery notice");

        Assert.Equal(1, quit);
        Assert.Equal(0, shows);
        Assert.NotNull(vm.LastResult);
        Assert.True(vm.LastResult!.Succeeded);
        Assert.All(vm.LastResult.OutputPaths, path => Assert.True(File.Exists(path)));
        Assert.Null(vm.NoticeMessage);
    }

    [Fact]
    public async Task StopAndQuit_LowDiskStopWhileConversionRuns_BlocksQuitAndShowsPersistentMessage()
    {
        var tray = new FakeTrayIndicator();
        using var folder = new TestFolder();
        var settingsService = new InMemorySettingsService(Settings(RecordingFormat.Mp3));
        AppSettings loaded = settingsService.Load();
        loaded.SaveFolder = folder.Path;
        settingsService.Save(loaded);
        var backend = new FakeAudioCaptureBackend();
        var shell = new RecordingShell();
        var probe = new FakeOutputDeviceProbe();
        var disk = new FakeDiskSpaceProvider();
        var conversionStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseConversion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var converter = new FakeConversionService
        {
            Handler = async (request, _, cancellationToken) =>
            {
                conversionStarted.TrySetResult();
                await releaseConversion.Task.WaitAsync(cancellationToken);
                string extension = request.TargetFormat.ToString().ToLowerInvariant();
                string output = Path.Combine(
                    request.OutputDirectory,
                    Path.GetFileNameWithoutExtension(request.SourcePath) + "." + extension);
                await File.WriteAllTextAsync(output, "converted", cancellationToken);
                bool originalDeleted = false;
                if (request.DeleteOriginalAfterSuccess && File.Exists(request.SourcePath))
                {
                    File.Delete(request.SourcePath);
                    originalDeleted = true;
                }
                return new ConversionResult(request.SourcePath, output, true, false, null, originalDeleted);
            },
        };
        await using var engine = new RecordingEngine(
            backend,
            converter,
            silenceSeconds: 10,
            zeroSignalSeconds: 2,
            diskSpace: disk,
            diskCheckInterval: TimeSpan.FromMilliseconds(20));
        var vm = new MainWindowViewModel(backend, settingsService, shell, probe, new InlineDispatcher(), engine, tray);
        int quit = 0;
        int shows = 0;
        vm.QuitRequested += () => quit++;
        vm.ShowMainWindowRequested += () => shows++;
        await StartAsync(vm);
        vm.SetWindowVisible(false);

        disk.AvailableBytes = 5L * 1024 * 1024;
        await conversionStarted.Task.WaitAsync(TimeSpan.FromSeconds(8));
        await Wait.UntilAsync(() => vm.WarningMessage is not null, what: "low disk stop warning");

        tray.OnStopAndQuit!();
        releaseConversion.TrySetResult();
        await Wait.UntilAsync(() => !vm.IsActive && (shows > 0 || quit > 0), what: "recording to finish");

        Assert.Equal(0, quit);
        Assert.True(shows >= 1);
        Assert.True(vm.HasResilienceMessage);
        Assert.Contains("disk space is low", vm.ResilienceMessage, StringComparison.OrdinalIgnoreCase);
        Assert.True(vm.LastResult!.Succeeded, vm.LastResult.Message);
        Assert.False(tray.IsVisible);
    }

    [Fact]
    public async Task StopAndQuit_WhenStopThrows_ShowsWindowWithErrorAndLaterStopAndQuitWorks()
    {
        var tray = new FakeTrayIndicator();
        await using var h = new VmHarness(settings: new InMemorySettingsService(Settings()), tray: tray);
        MainWindowViewModel vm = h.ViewModel;
        int quit = 0;
        int shows = 0;
        vm.QuitRequested += () => quit++;
        vm.ShowMainWindowRequested += () => shows++;
        await StartAsync(vm);
        vm.SetWindowVisible(false);

        FieldInfo engineField = typeof(MainWindowViewModel).GetField("_engine", BindingFlags.Instance | BindingFlags.NonPublic)!;
        engineField.SetValue(vm, System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(RecordingEngine)));
        tray.OnStopAndQuit!();
        await Wait.UntilAsync(() => vm.ErrorMessage is not null, what: "stop exception message");

        Assert.Equal(0, quit);
        Assert.True(shows >= 1);
        Assert.Contains("Could not stop cleanly", vm.ErrorMessage);

        engineField.SetValue(vm, h.Engine);
        int showsBeforeNormalStop = shows;
        await vm.StopAsync();
        await Wait.UntilAsync(
            () => !vm.IsActive && (shows > showsBeforeNormalStop || quit > 0),
            what: "normal stop after failed stop and quit");
        Assert.Equal(0, quit);

        await StartAsync(vm);
        vm.SetWindowVisible(false);
        tray.OnStopAndQuit!();
        await Wait.UntilAsync(() => quit == 1, what: "later stop and quit");
        Assert.Equal(1, quit);
        Assert.NotNull(vm.LastResult);
        Assert.True(vm.LastResult!.Succeeded);
        Assert.All(vm.LastResult.OutputPaths, path => Assert.True(File.Exists(path)));
    }

    [Fact]
    public async Task StopAsync_WhenNoRecordingActive_ShowsHiddenWindowWithoutTray()
    {
        var tray = new FakeTrayIndicator();
        await using var h = new VmHarness(settings: new InMemorySettingsService(Settings()), tray: tray);
        MainWindowViewModel vm = h.ViewModel;
        int quit = 0;
        int shows = 0;
        vm.QuitRequested += () => quit++;
        vm.ShowMainWindowRequested += () => shows++;
        vm.SetWindowVisible(false);
        Assert.False(tray.IsVisible);

        await vm.StopAsync();

        Assert.True(shows >= 1);
        Assert.Equal(0, quit);
    }

    [Fact]
    public async Task ChoosingTrayItemsTwice_DoesNoHarm()
    {
        var tray = new FakeTrayIndicator();
        await using var h = new VmHarness(settings: new InMemorySettingsService(Settings()), tray: tray);
        MainWindowViewModel vm = h.ViewModel;
        int quit = 0;
        int shows = 0;
        vm.QuitRequested += () => quit++;
        vm.ShowMainWindowRequested += () => shows++;
        await StartAsync(vm);
        vm.SetWindowVisible(false);

        tray.OnStopAndShowWindow!();
        tray.OnStopAndShowWindow!();
        await Wait.UntilAsync(() => !vm.IsActive, what: "double stop and show");
        tray.OnStopAndShowWindow!();

        Assert.Equal(0, quit);
        Assert.True(shows >= 1);

        await using var h2 = new VmHarness(settings: new InMemorySettingsService(Settings()), tray: tray);
        MainWindowViewModel vm2 = h2.ViewModel;
        int quit2 = 0;
        vm2.QuitRequested += () => quit2++;
        await StartAsync(vm2);
        vm2.SetWindowVisible(false);

        tray.OnStopAndQuit!();
        tray.OnStopAndQuit!();
        await Wait.UntilAsync(() => quit2 == 1, what: "double stop and quit");
        tray.OnStopAndQuit!();
        await Task.Delay(100);

        Assert.Equal(1, quit2);
    }

    [Fact]
    public void TrayMenu_KeepsSameNativeMenu_AndUpdatesItemsInPlace()
    {
        int shown = 0;
        int stopped = 0;
        int quit = 0;
        int stoppedAndShown = 0;
        int stoppedAndQuit = 0;
        var actions = new TrayMenuActions(
            () => shown++,
            () => stopped++,
            () => quit++,
            () => stoppedAndShown++,
            () => stoppedAndQuit++);
        var menu = new TrayMenu("Recording", actions);
        menu.SetWindowVisible(true);
        NativeMenu native = menu.Menu;
        Assert.Equal(["Recording", "-", "Show window", "Stop recording", "Quit"], Headers(native));

        menu.SetWindowVisible(false);
        Assert.Same(native, menu.Menu);
        Assert.Equal(["Recording", "-", "Show window", "Stop and show window", "Stop and quit"], Headers(native));

        menu.SetWindowVisible(true);
        Assert.Same(native, menu.Menu);
        Assert.Equal(["Recording", "-", "Show window", "Stop recording", "Quit"], Headers(native));

        menu.SetWindowVisible(false);
        menu.SetStatus("Paused");
        Assert.Equal(["Paused", "-", "Show window", "Stop and show window", "Stop and quit"], Headers(native));

        Click(Find(native, "Stop and show window"));
        Click(Find(native, "Stop and quit"));
        Assert.Equal(1, stoppedAndShown);
        Assert.Equal(1, stoppedAndQuit);
        Assert.Equal(0, stopped);
        Assert.Equal(0, quit);
        Assert.Equal(0, shown);

        menu.SetWindowVisible(true);
        Click(Find(native, "Stop recording"));
        Click(Find(native, "Quit"));
        Click(Find(native, "Show window"));
        Assert.Equal(1, stopped);
        Assert.Equal(1, quit);
        Assert.Equal(1, shown);
    }

    private static List<string> Headers(NativeMenu menu) =>
        menu.Items.Select(i => i is NativeMenuItem item ? item.Header?.ToString() ?? string.Empty : "-").ToList();

    private static NativeMenuItem Find(NativeMenu menu, string header) =>
        menu.Items.OfType<NativeMenuItem>().Single(i => i.Header?.ToString() == header);

    private static void Click(NativeMenuItem item)
    {
        FieldInfo? field = typeof(NativeMenuItem).GetField("Click", BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.NotNull(field);
        Delegate? handler = field!.GetValue(item) as Delegate;
        Assert.NotNull(handler);
        handler!.DynamicInvoke(item, EventArgs.Empty);
    }
}
