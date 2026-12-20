using SystemAudioRecording.App.Services;
using SystemAudioRecording.Core.Audio;
using SystemAudioRecording.Core.Conversion;
using SystemAudioRecording.Core.Models;
using SystemAudioRecording.Core.Recording;
using SystemAudioRecording.Core.Settings;

namespace SystemAudioRecording.App.Tests;

internal sealed class InMemorySettingsService : ISettingsService
{
    private AppSettings _current;

    public InMemorySettingsService(AppSettings? initial = null) => _current = (initial ?? new AppSettings()).Normalize();

    public int SaveCount { get; private set; }

    public AppSettings Load() => Clone(_current);

    public void Save(AppSettings settings)
    {
        _current = Clone(settings).Normalize();
        SaveCount++;
    }

    public AppSettings Stored => Clone(_current);

    private static AppSettings Clone(AppSettings settings) => new()
    {
        SaveFolder = settings.SaveFolder,
        Format = settings.Format,
        Mp3BitrateKbps = settings.Mp3BitrateKbps,
        OpusBitrateKbps = settings.OpusBitrateKbps,
        OutputMode = settings.OutputMode,
        DefaultMicrophoneId = settings.DefaultMicrophoneId,
        DefaultScope = settings.DefaultScope,
        DefaultApplicationId = settings.DefaultApplicationId,
        MicrophoneEnabled = settings.MicrophoneEnabled,
        ConsentAcknowledged = settings.ConsentAcknowledged,
        SpeakerCaptureMode = settings.SpeakerCaptureMode,
    };
}

internal sealed class RecordingShell : IAppShell
{
    public bool SupportsSystemSettings { get; set; } = true;
    public List<string> OpenedFolders { get; } = [];
    public List<bool> OpenedSettings { get; } = [];

    public void OpenFolder(string path) => OpenedFolders.Add(path);

    public void OpenSystemSettings(bool microphone) => OpenedSettings.Add(microphone);
}

internal sealed class FakeOutputDeviceProbe : IOutputDeviceProbe
{
    public OutputDeviceInfo Device { get; set; } = new("Test Device", OutputDeviceKind.Headphones);

    public Task<OutputDeviceInfo> GetDefaultOutputAsync(CancellationToken cancellationToken = default) =>
        Task.FromResult(Device);
}

internal sealed class TestFolder : IDisposable
{
    public TestFolder()
    {
        Path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "sar-app-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path);
    }

    public string Path { get; }

    public void Dispose()
    {
        try { Directory.Delete(Path, recursive: true); }
        catch { }
    }
}

internal static class Wait
{
    public static async Task UntilAsync(Func<bool> condition, int timeoutMilliseconds = 8_000, string? what = null)
    {
        long deadline = Environment.TickCount64 + timeoutMilliseconds;
        while (!condition())
        {
            if (Environment.TickCount64 > deadline)
                throw new TimeoutException($"Condition was not met in time: {what ?? "wait"}");
            await Task.Delay(15);
        }
    }
}

internal sealed class VmHarness : IAsyncDisposable
{
    public VmHarness(
        FakeAudioCaptureBackend? backend = null,
        InMemorySettingsService? settings = null,
        RecordingShell? shell = null,
        FakeOutputDeviceProbe? probe = null,
        TestFolder? folder = null,
        double silenceSeconds = 10,
        double zeroSignalSeconds = 2)
    {
        Backend = backend ?? new FakeAudioCaptureBackend();
        Settings = settings ?? new InMemorySettingsService();
        Shell = shell ?? new RecordingShell();
        Probe = probe ?? new FakeOutputDeviceProbe();
        Folder = folder ?? new TestFolder();
        AppSettings loaded = Settings.Load();
        if (string.IsNullOrWhiteSpace(loaded.SaveFolder))
        {
            loaded.SaveFolder = Folder.Path;
            Settings.Save(loaded);
        }

        Engine = new RecordingEngine(Backend, new AudioConversionService(), silenceSeconds: silenceSeconds, zeroSignalSeconds: zeroSignalSeconds);
        ViewModel = new SystemAudioRecording.App.ViewModels.MainWindowViewModel(
            Backend, Settings, Shell, Probe, new InlineDispatcher(), Engine);
    }

    public FakeAudioCaptureBackend Backend { get; }
    public InMemorySettingsService Settings { get; }
    public RecordingShell Shell { get; }
    public FakeOutputDeviceProbe Probe { get; }
    public TestFolder Folder { get; }
    public RecordingEngine Engine { get; }
    public SystemAudioRecording.App.ViewModels.MainWindowViewModel ViewModel { get; }

    public async ValueTask DisposeAsync()
    {
        await Engine.DisposeAsync();
        Folder.Dispose();
    }
}
