using System.IO;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using SystemAudioRecorder.App.Services;
using SystemAudioRecorder.App.ViewModels;
using TezaSoe.SystemAudioRecording.Core.Audio;
using TezaSoe.SystemAudioRecording.Core.Conversion;
using TezaSoe.SystemAudioRecording.Core.Models;
using TezaSoe.SystemAudioRecording.Core.Recovery;
using TezaSoe.SystemAudioRecording.Core.Recording;
using TezaSoe.SystemAudioRecording.Core.Settings;
using Xunit;

namespace SystemAudioRecorder.App.Tests;

public class ReviewFixesTests
{
    private static AppSettings Settings() => new()
    {
        ConsentAcknowledged = true,
        Format = RecordingFormat.Wav,
        OutputMode = OutputMode.Separate,
        MicrophoneEnabled = false,
        SpeakerCaptureMode = SpeakerCaptureMode.SystemAudio,
    };

    private static void SaveCrashedRecording(string folder, string id)
    {
        string baseName = "2026-12-17_10-00-00_system";
        string tempFile = "." + baseName + ".system.track.wav.part";
        var writer = new WavWriter(Path.Combine(folder, tempFile));
        writer.WriteFrames(new float[24_000 * 2], 24_000);
        writer.DisposeAsync().AsTask().GetAwaiter().GetResult();
        var manifest = new RecordingManifest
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
                new TrackManifest
                {
                    SourceKey = "system",
                    Kind = RecordingSourceKind.System,
                    DisplayName = "System",
                    TempFileName = tempFile,
                },
            ],
        };
        new PendingRecordingStore(folder).Save(manifest);
    }

    [Fact]
    public async Task Start_ClearsOldRecoveredMessage_AndStopAndQuitThenQuits()
    {
        var tray = new FakeTrayIndicator();
        await using var h = new VmHarness(settings: new InMemorySettingsService(Settings()), tray: tray);
        MainWindowViewModel vm = h.ViewModel;
        SaveCrashedRecording(h.Folder.Path, "recover-me");
        await vm.InitializeAsync();
        Assert.True(vm.HasCrashRepairPrompt);
        await vm.RecoverPendingCommand.ExecuteAsync(null);
        Assert.False(vm.HasCrashRepairPrompt);
        Assert.Null(vm.ResilienceMessage);
        Assert.True(vm.HasResult);
        Assert.StartsWith($"Recovered 1 file to {h.Folder.Path}:", vm.ResultMessage);
        Assert.Contains("2026-12-17_10-00-00_system", vm.ResultMessage);
        Assert.Contains(".wav", vm.ResultMessage);

        await vm.StartCommand.ExecuteAsync(null);
        await Wait.UntilAsync(() => vm.State == RecordingState.Recording, what: "recording");
        Assert.Null(vm.ResilienceMessage);
        Assert.Null(vm.ResultMessage);

        vm.SetWindowVisible(false);
        int quit = 0;
        vm.QuitRequested += () => quit++;
        Assert.NotNull(tray.OnStopAndQuit);
        tray.OnStopAndQuit!();
        await Wait.UntilAsync(() => quit == 1, what: "stop and quit to finish");
        Assert.Equal(1, quit);
    }

    [Fact]
    public async Task Start_KeepsCrashRepairPrompt_WhileRepairIsStillOpen()
    {
        await using var h = new VmHarness(settings: new InMemorySettingsService(Settings()));
        MainWindowViewModel vm = h.ViewModel;
        SaveCrashedRecording(h.Folder.Path, "still-open");
        await vm.InitializeAsync();
        Assert.True(vm.HasCrashRepairPrompt);
        string prompt = vm.CrashRepairMessage!;

        await vm.StartCommand.ExecuteAsync(null);
        await Wait.UntilAsync(() => vm.State == RecordingState.Recording, what: "recording");
        Assert.True(vm.HasCrashRepairPrompt);
        Assert.Equal(prompt, vm.CrashRepairMessage);

        await vm.StopAsync();
        await Wait.UntilAsync(() => !vm.IsActive, what: "recording to stop");
        Assert.True(vm.HasCrashRepairPrompt);
    }

    [Fact]
    public async Task LowDiskStop_AlwaysShowsItsMessage_EvenWithAnotherResilienceMessage()
    {
        var disk = new FakeDiskSpaceProvider();
        await using var h = new VmHarness(
            settings: new InMemorySettingsService(Settings()),
            diskSpace: disk,
            lowDiskWarnBytes: 200L * 1024 * 1024,
            lowDiskStopBytes: 20L * 1024 * 1024,
            diskCheckInterval: TimeSpan.FromMilliseconds(40));
        MainWindowViewModel vm = h.ViewModel;
        await vm.InitializeAsync();
        await vm.StartCommand.ExecuteAsync(null);
        await Wait.UntilAsync(() => vm.State == RecordingState.Recording, what: "recording");

        FakeAudioSource system = h.Backend.CreatedSources.Single(s => s.Kind == RecordingSourceKind.System);
        const string persistentMessage = "A capture problem was reported and stays visible.";
        system.SimulateFault(FaultKind.Other, persistentMessage, terminal: false);
        await Wait.UntilAsync(() => vm.ResilienceMessage?.Contains(persistentMessage, StringComparison.Ordinal) == true, what: "persistent fault message");

        disk.AvailableBytes = 5L * 1024 * 1024;
        await Wait.UntilAsync(
            () => vm.ResilienceMessage?.Contains("disk space is low", StringComparison.OrdinalIgnoreCase) == true,
            what: "low-disk message");

        Assert.Equal(RecordingState.Completed, vm.State);
        Assert.NotNull(vm.ResilienceMessage);
        Assert.Contains(persistentMessage, vm.ResilienceMessage, StringComparison.Ordinal);
        Assert.Contains("disk space is low", vm.ResilienceMessage, StringComparison.OrdinalIgnoreCase);
    }

    private sealed class HoldThenFailBackend : IAudioCaptureBackend
    {
        private readonly FakeAudioCaptureBackend _inner = new();
        private readonly TaskCompletionSource _started = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _release = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task Started => _started.Task;

        public void ReleaseFailure() => _release.TrySetResult();

        public string Name => _inner.Name;
        public BackendAvailability Availability => _inner.Availability;
        public Task<IReadOnlyList<AudioAppInfo>> GetActiveAppsAsync(CancellationToken cancellationToken = default) => _inner.GetActiveAppsAsync(cancellationToken);
        public Task<IReadOnlyList<AudioDeviceInfo>> GetMicrophonesAsync(CancellationToken cancellationToken = default) => _inner.GetMicrophonesAsync(cancellationToken);
        public Task<IAudioSource> CreateApplicationSourceAsync(string appId, AudioCaptureRequest request, CancellationToken cancellationToken = default) => _inner.CreateApplicationSourceAsync(appId, request, cancellationToken);
        public Task<IAudioSource> CreateMicrophoneSourceAsync(string? deviceId, AudioCaptureRequest request, CancellationToken cancellationToken = default) => _inner.CreateMicrophoneSourceAsync(deviceId, request, cancellationToken);

        public async Task<IAudioSource> CreateSystemSourceAsync(AudioCaptureRequest request, CancellationToken cancellationToken = default)
        {
            _started.TrySetResult();
            await _release.Task.WaitAsync(cancellationToken);
            throw new CaptureUnavailableException("System audio capture is unavailable right now.");
        }
    }

    [AvaloniaFact]
    public async Task StartFailure_WhileWindowHidden_ShowsWindowWithError()
    {
        var backend = new HoldThenFailBackend();
        var settings = new InMemorySettingsService(Settings());
        using var folder = new TestFolder();
        AppSettings loaded = settings.Load();
        loaded.SaveFolder = folder.Path;
        settings.Save(loaded);
        var shell = new RecordingShell();
        var probe = new FakeOutputDeviceProbe();
        var tray = new FakeTrayIndicator();
        await using var engine = new RecordingEngine(backend, new AudioConversionService());
        var vm = new MainWindowViewModel(
            backend,
            settings,
            shell,
            probe,
            new AvaloniaUiDispatcher(),
            engine,
            tray,
            recordingLibrary: new RecordingLibrary(Path.Combine(folder.Path, ".index.json")));
        var window = new MainWindow(vm);
        using var controller = new AppWindowController(window, vm);
        try
        {
            await vm.InitializeAsync();
            window.Show();
            Dispatcher.UIThread.RunJobs();

            Task start = vm.StartCommand.ExecuteAsync(null);
            await backend.Started.WaitAsync(TimeSpan.FromSeconds(5));
            await Wait.UntilAsync(() => vm.State == RecordingState.Starting, what: "starting state");

            window.Close();
            Dispatcher.UIThread.RunJobs();
            Assert.False(window.IsVisible);
            Assert.False(vm.IsWindowVisible);

            backend.ReleaseFailure();
            await start;
            await Wait.UntilAsync(() => !string.IsNullOrWhiteSpace(vm.ErrorMessage), what: "start error");
            Dispatcher.UIThread.RunJobs();

            Assert.True(window.IsVisible);
            Assert.True(vm.HasError);
            Assert.Contains("unavailable", vm.ErrorMessage, StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            controller.Dispose();
            if (window.IsVisible)
                window.Close();
        }
    }
}
