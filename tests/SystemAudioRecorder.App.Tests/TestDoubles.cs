using SystemAudioRecorder.App.Services;
using TezaSoe.SystemAudioRecording.Core.Audio;
using TezaSoe.SystemAudioRecording.Core.Conversion;
using TezaSoe.SystemAudioRecording.Core.Models;
using TezaSoe.SystemAudioRecording.Core.Recording;
using TezaSoe.SystemAudioRecording.Core.Settings;

namespace SystemAudioRecorder.App.Tests;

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
    public List<string> OpenedFiles { get; } = [];
    public List<string> OpenedUrls { get; } = [];
    public string? FolderToPick { get; set; }
    public List<string> FilesToPick { get; } = [];

    public void OpenFolder(string path) => OpenedFolders.Add(path);

    public void OpenSystemSettings(bool microphone) => OpenedSettings.Add(microphone);

    public void OpenFile(string path) => OpenedFiles.Add(path);

    public void OpenUrl(string url) => OpenedUrls.Add(url);

    public Task<string?> PickFolderAsync(string? startFolder) => Task.FromResult(FolderToPick);

    public Task<IReadOnlyList<string>> PickFilesAsync(string? startFolder) =>
        Task.FromResult<IReadOnlyList<string>>(FilesToPick.ToArray());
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

internal sealed class FakeTrayIndicator : ITrayIndicator
{
    public bool IsAvailable { get; set; } = true;
    public bool IsVisible { get; private set; }
    public bool FailShow { get; set; }
    public bool FailUpdate { get; set; }
    public int ShowCount { get; private set; }
    public int HideCount { get; private set; }
    public int UpdateCount { get; private set; }
    public string? LastStatusText { get; private set; }
    public bool WindowVisible { get; private set; } = true;
    public Action? OnShowWindow { get; private set; }
    public Action? OnStopRecording { get; private set; }
    public Action? OnQuit { get; private set; }
    public Action? OnStopAndShowWindow { get; private set; }
    public Action? OnStopAndQuit { get; private set; }

    public IReadOnlyList<string> MenuItems => WindowVisible
        ? ["Show window", "Stop recording", "Quit"]
        : ["Show window", "Stop and show window", "Stop and quit"];

    public void ShowRecording(string statusText, TrayMenuActions actions, bool windowVisible)
    {
        if (!IsAvailable)
            throw new InvalidOperationException("Tray is not available.");
        if (FailShow)
            throw new InvalidOperationException("Tray creation failed transiently.");
        ShowCount++;
        LastStatusText = statusText;
        WindowVisible = windowVisible;
        OnShowWindow = actions.ShowWindow;
        OnStopRecording = actions.StopRecording;
        OnQuit = actions.Quit;
        OnStopAndShowWindow = actions.StopAndShowWindow;
        OnStopAndQuit = actions.StopAndQuit;
        IsVisible = true;
    }

    public void UpdateRecording(string statusText, bool windowVisible)
    {
        if (FailUpdate)
            throw new InvalidOperationException("Tray update failed.");
        UpdateCount++;
        LastStatusText = statusText;
        WindowVisible = windowVisible;
        IsVisible = true;
    }

    public void Hide()
    {
        HideCount++;
        IsVisible = false;
    }
}

internal sealed class FakeConversionService : IAudioConversionService
{
    public List<ConversionRequest> Requests { get; } = [];

    public Func<ConversionRequest, IProgress<double>?, CancellationToken, Task<ConversionResult>>? Handler { get; set; }

    public async Task<ConversionResult> ConvertAsync(ConversionRequest request, IProgress<double>? progress = null, CancellationToken cancellationToken = default)
    {
        Requests.Add(request);
        if (Handler is not null)
            return await Handler(request, progress, cancellationToken);
        progress?.Report(0.5);
        string extension = request.TargetFormat.ToString().ToLowerInvariant();
        string output = System.IO.Path.Combine(request.OutputDirectory, System.IO.Path.GetFileNameWithoutExtension(request.SourcePath) + "." + extension);
        await System.IO.File.WriteAllTextAsync(output, "converted", cancellationToken);
        bool originalDeleted = false;
        if (request.DeleteOriginalAfterSuccess && System.IO.File.Exists(request.SourcePath))
        {
            System.IO.File.Delete(request.SourcePath);
            originalDeleted = true;
        }
        progress?.Report(1);
        return new ConversionResult(request.SourcePath, output, true, false, null, originalDeleted);
    }
}

internal sealed class FakeDiskSpaceProvider : IDiskSpaceProvider
{
    private readonly object _gate = new();
    private readonly List<string> _requestedFolders = [];
    private long _availableBytes = 50L * 1024 * 1024 * 1024;
    private int _activeReads;
    private int _maxConcurrentReads;

    public long AvailableBytes
    {
        get => Volatile.Read(ref _availableBytes);
        set => Volatile.Write(ref _availableBytes, value);
    }

    public ManualResetEventSlim? Gate { get; set; }

    public int ReadCount
    {
        get { lock (_gate) return _requestedFolders.Count; }
    }

    public int MaxConcurrentReads
    {
        get { lock (_gate) return _maxConcurrentReads; }
    }

    public IReadOnlyList<string> RequestedFolders
    {
        get { lock (_gate) return _requestedFolders.ToArray(); }
    }

    public long GetAvailableBytes(string folder)
    {
        long bytes = AvailableBytes;
        lock (_gate)
        {
            _requestedFolders.Add(folder);
            _activeReads++;
            _maxConcurrentReads = Math.Max(_maxConcurrentReads, _activeReads);
        }
        try
        {
            Gate?.Wait();
            return bytes;
        }
        finally
        {
            lock (_gate)
                _activeReads--;
        }
    }
}

internal sealed class FakeTimeProvider : TimeProvider
{
    private readonly object _gate = new();
    private readonly List<FakeTimer> _timers = [];
    private DateTimeOffset _now = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

    public int ActiveTimerCount
    {
        get { lock (_gate) return _timers.Count(t => t.Enabled); }
    }

    public override DateTimeOffset GetUtcNow()
    {
        lock (_gate)
            return _now;
    }

    public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
    {
        var timer = new FakeTimer(this, callback, state);
        lock (_gate)
            _timers.Add(timer);
        timer.Change(dueTime, period);
        return timer;
    }

    public void Advance(TimeSpan delta)
    {
        DateTimeOffset target;
        lock (_gate)
            target = _now + delta;
        while (true)
        {
            FakeTimer? next = null;
            lock (_gate)
            {
                foreach (FakeTimer timer in _timers)
                {
                    if (timer.Enabled && timer.NextDue <= target && (next is null || timer.NextDue < next.NextDue))
                        next = timer;
                }
                if (next is null)
                    _now = target;
            }
            if (next is null)
                return;
            DateTimeOffset fireAt;
            lock (_gate)
            {
                fireAt = next.NextDue;
                _now = fireAt;
                next.MarkFired(fireAt);
            }
            next.Fire();
        }
    }

    private void Remove(FakeTimer timer)
    {
        lock (_gate)
            _timers.Remove(timer);
    }

    private sealed class FakeTimer : ITimer
    {
        private readonly FakeTimeProvider _owner;
        private readonly TimerCallback _callback;
        private readonly object? _state;
        private TimeSpan _period = Timeout.InfiniteTimeSpan;

        public FakeTimer(FakeTimeProvider owner, TimerCallback callback, object? state)
        {
            _owner = owner;
            _callback = callback;
            _state = state;
        }

        public bool Enabled { get; private set; }
        public DateTimeOffset NextDue { get; private set; }

        public bool Change(TimeSpan dueTime, TimeSpan period)
        {
            lock (_owner._gate)
            {
                _period = period;
                if (dueTime == Timeout.InfiniteTimeSpan || dueTime < TimeSpan.Zero)
                {
                    Enabled = false;
                }
                else
                {
                    Enabled = true;
                    NextDue = _owner._now + dueTime;
                }
            }
            return true;
        }

        public void MarkFired(DateTimeOffset at)
        {
            if (_period == Timeout.InfiniteTimeSpan || _period <= TimeSpan.Zero)
                Enabled = false;
            else
                NextDue = at + _period;
        }

        public void Fire() => _callback(_state);

        public void Dispose()
        {
            Enabled = false;
            _owner.Remove(this);
        }

        public ValueTask DisposeAsync()
        {
            Dispose();
            return ValueTask.CompletedTask;
        }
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
        double zeroSignalSeconds = 2,
        ITrayIndicator? tray = null,
        IAudioConversionService? conversionService = null,
        IDiskSpaceProvider? diskSpace = null,
        long lowDiskWarnBytes = RecordingEngine.DefaultLowDiskWarnBytes,
        long lowDiskStopBytes = RecordingEngine.DefaultLowDiskStopBytes,
        TimeSpan? diskCheckInterval = null,
        TimeProvider? timeProvider = null,
        TimeSpan? firstFlushDelay = null,
        Action<DiskFlushTarget>? flushToDisk = null)
    {
        Backend = backend ?? new FakeAudioCaptureBackend();
        Settings = settings ?? new InMemorySettingsService();
        Shell = shell ?? new RecordingShell();
        Probe = probe ?? new FakeOutputDeviceProbe();
        Folder = folder ?? new TestFolder();
        Tray = tray;
        ConversionService = conversionService;
        AppSettings loaded = Settings.Load();
        if (string.IsNullOrWhiteSpace(loaded.SaveFolder))
        {
            loaded.SaveFolder = Folder.Path;
            Settings.Save(loaded);
        }

        Engine = new RecordingEngine(
            Backend,
            new AudioConversionService(),
            silenceSeconds: silenceSeconds,
            zeroSignalSeconds: zeroSignalSeconds,
            diskSpace: diskSpace,
            lowDiskWarnBytes: lowDiskWarnBytes,
            lowDiskStopBytes: lowDiskStopBytes,
            diskCheckInterval: diskCheckInterval,
            firstFlushDelay: firstFlushDelay,
            flushToDisk: flushToDisk);
        ViewModel = new SystemAudioRecorder.App.ViewModels.MainWindowViewModel(
            Backend, Settings, Shell, Probe, new InlineDispatcher(), Engine, tray, conversionService,
            new SystemAudioRecorder.App.Services.RecordingLibrary(Path.Combine(Folder.Path, ".recording-index.json")),
            diskSpace,
            timeProvider);
    }

    public FakeAudioCaptureBackend Backend { get; }
    public InMemorySettingsService Settings { get; }
    public RecordingShell Shell { get; }
    public FakeOutputDeviceProbe Probe { get; }
    public TestFolder Folder { get; }
    public RecordingEngine Engine { get; }
    public ITrayIndicator? Tray { get; }
    public IAudioConversionService? ConversionService { get; }
    public SystemAudioRecorder.App.ViewModels.MainWindowViewModel ViewModel { get; }

    public async ValueTask DisposeAsync()
    {
        await Engine.DisposeAsync();
        Folder.Dispose();
    }
}
