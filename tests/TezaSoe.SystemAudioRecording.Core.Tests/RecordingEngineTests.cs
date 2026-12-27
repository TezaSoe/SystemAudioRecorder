using System.Diagnostics;
using TezaSoe.SystemAudioRecording.Core.Audio;
using TezaSoe.SystemAudioRecording.Core.Conversion;
using TezaSoe.SystemAudioRecording.Core.Models;
using TezaSoe.SystemAudioRecording.Core.Recording;
using Xunit;

namespace TezaSoe.SystemAudioRecording.Core.Tests;

public class RecordingEngineTests
{
    private static RecordingRequest Request(string folder, OutputMode mode, RecordingFormat format, params RecordingSourceRequest[] sources) =>
        new(folder, mode, format, AppConstants.DefaultMp3BitrateKbps, AppConstants.DefaultOpusBitrateKbps, sources);

    private static async Task WaitUntilAsync(Func<bool> condition, int timeoutMilliseconds = 5_000)
    {
        long deadline = Environment.TickCount64 + timeoutMilliseconds;
        while (!condition())
        {
            if (Environment.TickCount64 > deadline)
                throw new TimeoutException("Condition was not met in time.");
            await Task.Delay(20);
        }
    }

    private static async Task WaitUntilElapsedAsync(
        Func<RecordingStatus?> latest,
        double minimumSeconds,
        int timeoutMilliseconds)
    {
        long deadline = Environment.TickCount64 + timeoutMilliseconds;
        while (latest() is not { } status || status.Elapsed.TotalSeconds < minimumSeconds)
        {
            if (Environment.TickCount64 > deadline)
                throw new TimeoutException(
                    $"Engine clock was only {latest()?.Elapsed.TotalSeconds:0.00} s after {timeoutMilliseconds} ms; expected at least {minimumSeconds:0.0} s.");
            await Task.Delay(20);
        }
    }

    [Fact]
    public async Task SeparateRecording_WritesAlignedTracksWithIndependentTones_AndPauseExcludesTime()
    {
        using var folder = new TempFolder();
        var backend = new FakeAudioCaptureBackend(new FakeBackendOptions(SystemToneHz: 440, MicrophoneToneHz: 220, Amplitude: 0.4));
        var engine = new RecordingEngine(backend, new AudioConversionService());
        RecordingStatus? latest = null;
        engine.StatusUpdated += s => latest = s;
        try
        {
            Stopwatch wall = Stopwatch.StartNew();
            await engine.StartAsync(Request(folder.Path, OutputMode.Separate, RecordingFormat.Wav,
                new RecordingSourceRequest(RecordingSourceKind.System),
                new RecordingSourceRequest(RecordingSourceKind.Microphone)));
            await WaitUntilAsync(() => latest is not null, 2_000);
            double startElapsed = latest!.Elapsed.TotalSeconds;
            await WaitUntilAsync(() => latest!.Elapsed.TotalSeconds >= startElapsed + 1.3, 10_000);
            await engine.PauseAsync();
            Assert.Equal(RecordingState.Paused, engine.State);
            await Task.Delay(400);
            await engine.ResumeAsync();
            Assert.Equal(RecordingState.Recording, engine.State);
            double resumeElapsed = latest!.Elapsed.TotalSeconds;
            await WaitUntilAsync(() => latest!.Elapsed.TotalSeconds >= resumeElapsed + 0.5, 10_000);
            RecordingResult result = await engine.StopAsync();
            wall.Stop();

            Assert.True(result.Succeeded, result.Message);
            Assert.Equal(RecordingState.Completed, engine.State);
            Assert.Equal(2, result.OutputPaths.Count);
            string systemPath = Assert.Single(result.OutputPaths, p => p.Contains("_system"));
            string micPath = Assert.Single(result.OutputPaths, p => p.Contains("_microphone"));
            using var systemReader = new WavReader(systemPath);
            using var micReader = new WavReader(micPath);

            // About 1.8 s of active recording; the 0.4 s pause must not appear in either track.
            // Compare with the engine's own clock so a slow runner does not fail the window.
            Assert.NotNull(latest);
            double engineSeconds = latest!.Elapsed.TotalSeconds;
            Assert.True(engineSeconds >= 1.45, $"Engine clock was only {engineSeconds:0.00} s.");
            Assert.True(wall.Elapsed.TotalSeconds - engineSeconds >= 0.35,
                $"Engine clock {engineSeconds:0.00} s must exclude the 0.4 s pause; wall time was {wall.Elapsed.TotalSeconds:0.00} s.");
            Assert.InRange(systemReader.Duration.TotalSeconds, engineSeconds - 0.35, engineSeconds + 0.35);
            Assert.InRange(micReader.Duration.TotalSeconds, engineSeconds - 0.35, engineSeconds + 0.35);
            Assert.True(Math.Abs(systemReader.FrameCount - micReader.FrameCount) < 48_000 * 0.05,
                $"Track lengths differ by {Math.Abs(systemReader.FrameCount - micReader.FrameCount) / 48.0:0.0} ms.");

            float[] system = systemReader.ReadAllForTests();
            float[] mic = micReader.ReadAllForTests();
            // A resumed stream may start at any phase, so measure each active segment around the pause seam.
            ReadOnlySpan<float> systemBefore = system.AsSpan(0, 48_000 * 2);
            ReadOnlySpan<float> systemAfter = system.AsSpan(system.Length - 12_000 * 2);
            ReadOnlySpan<float> micBefore = mic.AsSpan(0, 48_000 * 2);
            ReadOnlySpan<float> micAfter = mic.AsSpan(mic.Length - 12_000 * 2);
            Assert.InRange(TestAudio.AmplitudeAt(systemBefore, 440), 0.35, 0.45);
            Assert.InRange(TestAudio.AmplitudeAt(systemAfter, 440), 0.35, 0.45);
            Assert.True(TestAudio.AmplitudeAt(systemBefore, 220) < 0.03);
            Assert.True(TestAudio.AmplitudeAt(systemAfter, 220) < 0.03);
            Assert.InRange(TestAudio.AmplitudeAt(micBefore, 220), 0.35, 0.45);
            Assert.InRange(TestAudio.AmplitudeAt(micAfter, 220), 0.35, 0.45);
            Assert.True(TestAudio.AmplitudeAt(micBefore, 440) < 0.03);
            Assert.True(TestAudio.AmplitudeAt(micAfter, 440) < 0.03);
        }
        finally
        {
            await engine.DisposeAsync();
        }
    }

    [Fact]
    public async Task PausedRecording_KeepsAudioCapturedWhileTheWorkerWasBusy()
    {
        using var folder = new TempFolder();
        var backend = new FakeAudioCaptureBackend(new FakeBackendOptions(SystemToneHz: 440, MicrophoneToneHz: 220, Amplitude: 0.4));
        var engine = new RecordingEngine(backend, new AudioConversionService());
        var statuses = new List<RecordingStatus>();
        using var blocked = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        int blockOnce = 0;
        engine.StatusUpdated += status =>
        {
            lock (statuses)
                statuses.Add(status);
            if (Volatile.Read(ref blockOnce) == 0
                && status.Tracks.Any(t => !t.IsSilent)
                && Interlocked.Exchange(ref blockOnce, 1) == 0)
            {
                blocked.Set();
                release.Wait(TimeSpan.FromSeconds(5));
            }
        };
        try
        {
            await engine.StartAsync(Request(folder.Path, OutputMode.Separate, RecordingFormat.Wav,
                new RecordingSourceRequest(RecordingSourceKind.System),
                new RecordingSourceRequest(RecordingSourceKind.Microphone)));
            Assert.True(blocked.Wait(TimeSpan.FromSeconds(5)), "The worker did not reach the status handler.");

            Task pauseTask = Task.Run(() => engine.PauseAsync());
            await Task.Delay(400);
            release.Set();
            await pauseTask;
            Assert.Equal(RecordingState.Paused, engine.State);

            int statusCountAtPause;
            lock (statuses)
                statusCountAtPause = statuses.Count;
            // The clock is stopped while paused; the next status reports the pause seam.
            await WaitUntilAsync(() =>
            {
                lock (statuses)
                    return statuses.Count > statusCountAtPause;
            }, 2_000);

            await engine.ResumeAsync();
            Assert.Equal(RecordingState.Recording, engine.State);
            double resumeElapsed;
            lock (statuses)
                resumeElapsed = statuses[^1].Elapsed.TotalSeconds;
            await WaitUntilAsync(() =>
            {
                lock (statuses)
                    return statuses[^1].Elapsed.TotalSeconds >= resumeElapsed + 0.5;
            }, 5_000);
            RecordingResult result = await engine.StopAsync();

            Assert.True(result.Succeeded, result.Message);

            string systemPath = Assert.Single(result.OutputPaths, p => p.Contains("_system"));
            string micPath = Assert.Single(result.OutputPaths, p => p.Contains("_microphone"));
            using var systemReader = new WavReader(systemPath);
            using var micReader = new WavReader(micPath);
            FakeAudioSource systemSource = Assert.Single(backend.CreatedSources, s => s.Kind == RecordingSourceKind.System);
            FakeAudioSource micSource = Assert.Single(backend.CreatedSources, s => s.Kind == RecordingSourceKind.Microphone);
            float[] system = systemReader.ReadAllForTests();
            float[] mic = micReader.ReadAllForTests();
            AssertTrackMatchesDelivered(system, systemReader.SampleRate, systemReader.Channels, systemSource.TotalGeneratedFrames, "System");
            AssertTrackMatchesDelivered(mic, micReader.SampleRate, micReader.Channels, micSource.TotalGeneratedFrames, "Microphone");
            AssertToneAfterFirstAudibleFrame(system, systemReader.SampleRate, systemReader.Channels, 440, "System");
            AssertToneAfterFirstAudibleFrame(mic, micReader.SampleRate, micReader.Channels, 220, "Microphone");
        }
        finally
        {
            release.Set();
            await engine.DisposeAsync();
        }
    }

    private const float SilenceThreshold = 1f / 32768f;
    private const int LongSilenceFrames = 48;

    private static bool IsSilentFrame(ReadOnlySpan<float> samples, int frame, int channels)
    {
        for (int channel = 0; channel < channels; channel++)
        {
            if (Math.Abs(samples[frame * channels + channel]) > SilenceThreshold)
                return false;
        }

        return true;
    }

    private static long CountAudibleFrames(ReadOnlySpan<float> samples, int channels)
    {
        long audible = 0;
        int silentRun = 0;
        int frameCount = samples.Length / channels;
        for (int frame = 0; frame < frameCount; frame++)
        {
            if (IsSilentFrame(samples, frame, channels))
            {
                silentRun++;
                continue;
            }

            if (silentRun < LongSilenceFrames)
                audible += silentRun;
            silentRun = 0;
            audible++;
        }

        if (silentRun < LongSilenceFrames)
            audible += silentRun;
        return audible;
    }

    private static void AssertTrackMatchesDelivered(ReadOnlySpan<float> samples, int sampleRate, int channels, long generatedFrames, string track)
    {
        long audibleFrames = CountAudibleFrames(samples, channels);
        long toleranceFrames = sampleRate / 100;
        Assert.True(Math.Abs(audibleFrames - generatedFrames) <= toleranceFrames,
            $"{track} file holds {audibleFrames} audible frames but the source generated {generatedFrames} frames (difference {audibleFrames - generatedFrames} frames, allowed {toleranceFrames}).");
    }

    private static void AssertToneAfterFirstAudibleFrame(ReadOnlySpan<float> samples, int sampleRate, int channels, double frequencyHz, string track)
    {
        int frameCount = samples.Length / channels;
        int firstAudible = 0;
        while (firstAudible < frameCount && IsSilentFrame(samples, firstAudible, channels))
            firstAudible++;
        int windowFrames = (int)Math.Round(0.2 * sampleRate);
        Assert.True(firstAudible + windowFrames <= frameCount,
            $"{track} track has only {frameCount - firstAudible} frames from the first audible frame; need {windowFrames} for the tone window.");
        ReadOnlySpan<float> window = samples.Slice(firstAudible * channels, windowFrames * channels);
        Assert.InRange(TestAudio.AmplitudeAt(window, frequencyHz), 0.35, 0.45);
    }

    [Fact]
    public async Task SeparateRecording_EqualizesTrackEnds_WhenOneSourceStartsLate()
    {
        using var folder = new TempFolder();
        var backend = new DelayedMicrophoneBackend(
            new FakeAudioCaptureBackend(new FakeBackendOptions(SystemToneHz: 440, MicrophoneToneHz: 220, Amplitude: 0.4)),
            TimeSpan.FromMilliseconds(150));
        var engine = new RecordingEngine(backend, new AudioConversionService());
        try
        {
            await engine.StartAsync(Request(folder.Path, OutputMode.Separate, RecordingFormat.Wav,
                new RecordingSourceRequest(RecordingSourceKind.System),
                new RecordingSourceRequest(RecordingSourceKind.Microphone)));
            await Task.Delay(1_000);
            RecordingResult result = await engine.StopAsync();

            Assert.True(result.Succeeded, result.Message);
            string systemPath = Assert.Single(result.OutputPaths, p => p.Contains("_system"));
            string micPath = Assert.Single(result.OutputPaths, p => p.Contains("_microphone"));
            var systemReader = new WavReader(systemPath);
            var micReader = new WavReader(micPath);
            Assert.True(Math.Abs(systemReader.FrameCount - micReader.FrameCount) < 48_000 * 0.05,
                $"Track lengths must match when one source starts late: system {systemReader.FrameCount}, mic {micReader.FrameCount} frames.");
        }
        finally
        {
            await engine.DisposeAsync();
        }
    }

    private sealed class DelayedMicrophoneBackend(IAudioCaptureBackend inner, TimeSpan delay) : IAudioCaptureBackend
    {
        public string Name => inner.Name;
        public BackendAvailability Availability => inner.Availability;
        public Task<IReadOnlyList<AudioAppInfo>> GetActiveAppsAsync(CancellationToken cancellationToken = default)
            => inner.GetActiveAppsAsync(cancellationToken);
        public Task<IReadOnlyList<AudioDeviceInfo>> GetMicrophonesAsync(CancellationToken cancellationToken = default)
            => inner.GetMicrophonesAsync(cancellationToken);
        public Task<IAudioSource> CreateSystemSourceAsync(AudioCaptureRequest request, CancellationToken cancellationToken = default)
            => inner.CreateSystemSourceAsync(request, cancellationToken);
        public Task<IAudioSource> CreateApplicationSourceAsync(string appId, AudioCaptureRequest request, CancellationToken cancellationToken = default)
            => inner.CreateApplicationSourceAsync(appId, request, cancellationToken);
        public async Task<IAudioSource> CreateMicrophoneSourceAsync(string? deviceId, AudioCaptureRequest request, CancellationToken cancellationToken = default)
        {
            IAudioSource source = await inner.CreateMicrophoneSourceAsync(deviceId, request, cancellationToken);
            return new DelayedStartSource(source, delay);
        }
    }

    private sealed class DelayedStartSource(IAudioSource inner, TimeSpan delay) : IAudioSource
    {
        public string Id => inner.Id;
        public string DisplayName => inner.DisplayName;
        public RecordingSourceKind Kind => inner.Kind;
        public AudioStreamFormat Format => inner.Format;
        public bool IsRunning => inner.IsRunning;
        public event Action<SourceFault>? Faulted
        {
            add => inner.Faulted += value;
            remove => inner.Faulted -= value;
        }
        public void Start(IAudioSink sink)
        {
            Thread.Sleep(delay);
            inner.Start(sink);
        }
        public void Stop() => inner.Stop();
        public void Dispose() => inner.Dispose();
    }

    [Fact]
    public async Task MixedAndBothModes_ProduceMixedFileAndKeepTrackFilesWhenRequested()
    {
        using var mixedFolder = new TempFolder();
        var backend = new FakeAudioCaptureBackend(new FakeBackendOptions(Amplitude: 0.3));
        var engine = new RecordingEngine(backend, new AudioConversionService());
        try
        {
            await engine.StartAsync(Request(mixedFolder.Path, OutputMode.Mixed, RecordingFormat.Wav,
                new RecordingSourceRequest(RecordingSourceKind.System),
                new RecordingSourceRequest(RecordingSourceKind.Microphone)));
            await Task.Delay(900);
            RecordingResult mixed = await engine.StopAsync();
            Assert.True(mixed.Succeeded, mixed.Message);
            string mixedPath = Assert.Single(mixed.OutputPaths);
            Assert.DoesNotContain("_system", mixedPath);
            float[] samples = TestAudio.ReadAll(mixedPath);
            Assert.True(TestAudio.AmplitudeAt(samples, 440) > 0.25);
            Assert.True(TestAudio.AmplitudeAt(samples, 220) > 0.25);
            Assert.DoesNotContain(Directory.GetFiles(mixedFolder.Path), f => f.EndsWith(".part") || f.EndsWith(".mixpart"));

            using var bothFolder = new TempFolder();
            await engine.StartAsync(Request(bothFolder.Path, OutputMode.Both, RecordingFormat.Wav,
                new RecordingSourceRequest(RecordingSourceKind.System),
                new RecordingSourceRequest(RecordingSourceKind.Microphone)));
            await Task.Delay(800);
            RecordingResult both = await engine.StopAsync();
            Assert.True(both.Succeeded, both.Message);
            Assert.Equal(3, both.OutputPaths.Count);
            string mixedOfBoth = Assert.Single(both.OutputPaths, p => !p.Contains("_system") && !p.Contains("_microphone"));
            float[] bothSamples = TestAudio.ReadAll(mixedOfBoth);
            Assert.True(TestAudio.AmplitudeAt(bothSamples, 440) > 0.25);
            Assert.True(TestAudio.AmplitudeAt(bothSamples, 220) > 0.25);
            Assert.Equal(3, Directory.GetFiles(bothFolder.Path, "*.wav").Length);
        }
        finally
        {
            await engine.DisposeAsync();
        }
    }

    [Fact]
    public async Task ApplicationOnly_RecordsSelectedAppTone_AndMicrophoneOnlyAlsoWorks()
    {
        using var folder = new TempFolder();
        var backend = new FakeAudioCaptureBackend(new FakeBackendOptions(ApplicationAToneHz: 440, ApplicationBToneHz: 1000, Amplitude: 0.4));
        var engine = new RecordingEngine(backend, new AudioConversionService());
        try
        {
            await engine.StartAsync(Request(folder.Path, OutputMode.Separate, RecordingFormat.Wav,
                new RecordingSourceRequest(RecordingSourceKind.Application, ApplicationId: "fake-b", ApplicationName: "Fake Player B")));
            await Task.Delay(800);
            RecordingResult appResult = await engine.StopAsync();
            Assert.True(appResult.Succeeded, appResult.Message);
            string appPath = Assert.Single(appResult.OutputPaths);
            Assert.Contains("fake-player-b", appPath);
            float[] appSamples = TestAudio.ReadAll(appPath);
            Assert.InRange(TestAudio.AmplitudeAt(appSamples, 1000), 0.35, 0.45);
            Assert.True(TestAudio.AmplitudeAt(appSamples, 440) < 0.03);

            await engine.StartAsync(Request(folder.Path, OutputMode.Separate, RecordingFormat.Wav,
                new RecordingSourceRequest(RecordingSourceKind.Microphone, MicrophoneDeviceId: "fake-mic")));
            await Task.Delay(800);
            RecordingResult micResult = await engine.StopAsync();
            Assert.True(micResult.Succeeded, micResult.Message);
            string micPath = Assert.Single(micResult.OutputPaths);
            Assert.Contains("_microphone.wav", micPath);
            float[] micSamples = TestAudio.ReadAll(micPath);
            Assert.InRange(TestAudio.AmplitudeAt(micSamples, 220), 0.35, 0.45);
            Assert.True(TestAudio.AmplitudeAt(micSamples, 440) < 0.03);
        }
        finally
        {
            await engine.DisposeAsync();
        }
    }

    [Fact]
    public async Task Mp3Recording_ConvertsOnStopVerifiesAndRemovesWav()
    {
        using var folder = new TempFolder();
        var backend = new FakeAudioCaptureBackend(new FakeBackendOptions(Amplitude: 0.4));
        var engine = new RecordingEngine(backend, new AudioConversionService());
        RecordingStatus? latest = null;
        engine.StatusUpdated += s => latest = s;
        try
        {
            await engine.StartAsync(Request(folder.Path, OutputMode.Separate, RecordingFormat.Mp3,
                new RecordingSourceRequest(RecordingSourceKind.System)));
            await WaitUntilElapsedAsync(() => latest, 1.0, timeoutMilliseconds: 6_000);
            RecordingResult result = await engine.StopAsync();

            Assert.True(result.Succeeded, result.Message);
            Assert.Empty(result.ConversionErrors);
            Assert.NotNull(latest);
            double engineSeconds = latest!.Elapsed.TotalSeconds;
            string mp3 = Assert.Single(result.OutputPaths);
            Assert.EndsWith(".mp3", mp3);
            Assert.True(File.Exists(mp3));
            Assert.Empty(Directory.GetFiles(folder.Path, "*.wav"));
            Assert.Empty(Directory.GetFiles(folder.Path, "*.part"));
            Assert.InRange(TestAudio.DurationSeconds(mp3), engineSeconds - 0.35, engineSeconds + 0.35);
            Assert.True(TestAudio.AmplitudeAt(TestAudio.ReadAll(mp3), 440) > 0.3);
        }
        finally
        {
            await engine.DisposeAsync();
        }
    }

    [Fact]
    public async Task OpusRecording_ConvertsOnStopVerifiesAndRemovesWav()
    {
        using var folder = new TempFolder();
        var backend = new FakeAudioCaptureBackend(new FakeBackendOptions(Amplitude: 0.4));
        var engine = new RecordingEngine(backend, new AudioConversionService());
        RecordingStatus? latest = null;
        engine.StatusUpdated += s => latest = s;
        try
        {
            await engine.StartAsync(Request(folder.Path, OutputMode.Separate, RecordingFormat.Opus,
                new RecordingSourceRequest(RecordingSourceKind.System)));
            await WaitUntilElapsedAsync(() => latest, 1.0, timeoutMilliseconds: 6_000);
            RecordingResult result = await engine.StopAsync();

            Assert.True(result.Succeeded, result.Message);
            Assert.Empty(result.ConversionErrors);
            Assert.NotNull(latest);
            double engineSeconds = latest!.Elapsed.TotalSeconds;
            string opus = Assert.Single(result.OutputPaths);
            Assert.EndsWith(".opus", opus);
            Assert.True(File.Exists(opus));
            Assert.Empty(Directory.GetFiles(folder.Path, "*.wav"));
            Assert.Empty(Directory.GetFiles(folder.Path, "*.part"));
            Assert.InRange(TestAudio.DurationSeconds(opus), engineSeconds - 0.35, engineSeconds + 0.35);
            Assert.True(TestAudio.AmplitudeAt(TestAudio.ReadAll(opus), 440) > 0.25);
        }
        finally
        {
            await engine.DisposeAsync();
        }
    }

    [Fact]
    public async Task SilentSource_RaisesExplainedWarningAndStillKeepsFile()
    {
        using var folder = new TempFolder();
        var backend = new FakeAudioCaptureBackend(new FakeBackendOptions(Silent: true));
        var engine = new RecordingEngine(backend, new AudioConversionService(), silenceSeconds: 0.35);
        var messages = new List<RecordingMessage>();
        engine.Message += m => messages.Add(m);
        try
        {
            await engine.StartAsync(Request(folder.Path, OutputMode.Separate, RecordingFormat.Wav,
                new RecordingSourceRequest(RecordingSourceKind.System)));
            await WaitUntilAsync(() => messages.Any(m => m.Text.Contains("No audio has been detected")), 3_000);
            await Task.Delay(150);
            RecordingResult result = await engine.StopAsync();

            Assert.True(result.Succeeded, result.Message);
            string message = Assert.Single(messages, m => m.Text.Contains("No audio has been detected")).Text;
            Assert.Contains("Nothing may be playing", message);
            Assert.Contains("permission", message, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("protected", message, StringComparison.OrdinalIgnoreCase);
            string path = Assert.Single(result.OutputPaths);
            Assert.True(new WavReader(path).FrameCount > 0);
        }
        finally
        {
            await engine.DisposeAsync();
        }
    }

    [Fact]
    public async Task TerminalSourceFault_StopsCleanlyKeepsFileAndReportsReason()
    {
        using var folder = new TempFolder();
        var backend = new FakeAudioCaptureBackend();
        var engine = new RecordingEngine(backend, new AudioConversionService());
        var completed = new TaskCompletionSource<RecordingResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        engine.Completed += r => completed.TrySetResult(r);
        try
        {
            await engine.StartAsync(Request(folder.Path, OutputMode.Separate, RecordingFormat.Wav,
                new RecordingSourceRequest(RecordingSourceKind.Application, ApplicationId: "fake-a", ApplicationName: "Fake Player A")));
            await Task.Delay(500);
            backend.CreatedSources[0].SimulateFault(FaultKind.AppExited, "Fake Player A exited. The recording was saved.", true);
            RecordingResult result = await completed.Task.WaitAsync(TimeSpan.FromSeconds(8));

            Assert.True(result.Succeeded, result.Message);
            Assert.Contains("exited", result.Message, StringComparison.OrdinalIgnoreCase);
            string output = Assert.Single(result.OutputPaths);
            Assert.True(new WavReader(output).FrameCount > 0);
            Assert.Equal(RecordingState.Completed, engine.State);
        }
        finally
        {
            await engine.DisposeAsync();
        }
    }

    [Fact]
    public async Task MissingOrReadOnlyFolder_FailsBeforeCreatingSources_AndUnavailableAppNeverFallsBackToSystem()
    {
        using var folder = new TempFolder();
        var backend = new FakeAudioCaptureBackend();
        var engine = new RecordingEngine(backend, new AudioConversionService());
        try
        {
            string missing = folder.File("does-not-exist");
            await Assert.ThrowsAsync<RecordingFolderUnavailableException>(() => engine.StartAsync(Request(missing, OutputMode.Separate, RecordingFormat.Wav,
                new RecordingSourceRequest(RecordingSourceKind.System))));
            Assert.Equal(RecordingState.Idle, engine.State);
            Assert.Empty(backend.CreatedSources);

            if (!OperatingSystem.IsWindows())
            {
                string readOnly = folder.File("readonly");
                Directory.CreateDirectory(readOnly);
                File.SetUnixFileMode(readOnly, UnixFileMode.UserRead | UnixFileMode.UserExecute | UnixFileMode.GroupRead | UnixFileMode.GroupExecute | UnixFileMode.OtherRead | UnixFileMode.OtherExecute);
                try
                {
                    await Assert.ThrowsAsync<RecordingFolderUnavailableException>(() => engine.StartAsync(Request(readOnly, OutputMode.Separate, RecordingFormat.Wav,
                        new RecordingSourceRequest(RecordingSourceKind.System))));
                    Assert.Equal(RecordingState.Idle, engine.State);
                    Assert.Empty(backend.CreatedSources);
                }
                finally
                {
                    File.SetUnixFileMode(readOnly, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
                }
            }

            backend.ApplicationAvailable = false;
            backend.ApplicationUnavailableReason = "Process loopback needs Windows 11.";
            CaptureUnavailableException unavailable = await Assert.ThrowsAsync<CaptureUnavailableException>(() => engine.StartAsync(
                Request(folder.Path, OutputMode.Separate, RecordingFormat.Wav,
                    new RecordingSourceRequest(RecordingSourceKind.Application, ApplicationId: "fake-a", ApplicationName: "Fake Player A"))));
            Assert.Contains("Windows 11", unavailable.Message);
            Assert.Equal(RecordingState.Idle, engine.State);
            Assert.DoesNotContain(Directory.GetFiles(folder.Path), f => f.EndsWith(".wav") || f.EndsWith(".part"));
        }
        finally
        {
            await engine.DisposeAsync();
        }
    }

    [Fact]
    public async Task MacA1_SourceWithNoCallbacksForSeveralSeconds_ThenRealAudio_KeepsFullLengthAndPlacesAudioAtCaptureTime()
    {
        using var folder = new TempFolder();
        const int delayMs = 1500;
        var backend = new FakeAudioCaptureBackend(new FakeBackendOptions(
            SystemToneHz: 440, MicrophoneToneHz: 220, Amplitude: 0.4,
            InitialDelayMilliseconds: delayMs));
        var engine = new RecordingEngine(backend, new AudioConversionService(), silenceSeconds: 10);
        var messages = new List<RecordingMessage>();
        engine.Message += messages.Add;
        RecordingStatus? latest = null;
        engine.StatusUpdated += s => latest = s;
        try
        {
            await engine.StartAsync(Request(folder.Path, OutputMode.Separate, RecordingFormat.Wav,
                new RecordingSourceRequest(RecordingSourceKind.System),
                new RecordingSourceRequest(RecordingSourceKind.Microphone)));

            // No audio block has arrived yet, but the recording is already running and its clock advances.
            await WaitUntilAsync(() => latest is not null && latest.Elapsed.TotalSeconds >= 0.8);
            Assert.Equal(RecordingState.Recording, engine.State);
            RecordingStatus status = latest!;
            Assert.True(status.Elapsed.TotalSeconds >= 0.8, $"Elapsed was only {status.Elapsed.TotalSeconds:0.00} s before any callbacks arrived.");
            Assert.Equal(2, status.Tracks.Count);
            Assert.All(status.Tracks, t => Assert.Equal(0f, t.Level.Peak));

            await Task.Delay(delayMs + 1100);
            Assert.Equal(RecordingState.Recording, engine.State);
            RecordingResult result = await engine.StopAsync();

            Assert.True(result.Succeeded, result.Message);
            Assert.DoesNotContain(messages, m => m.Text.Contains("stopped", StringComparison.OrdinalIgnoreCase) || m.Text.Contains("recovered", StringComparison.OrdinalIgnoreCase));
            string systemPath = Assert.Single(result.OutputPaths, p => p.Contains("_system"));
            string micPath = Assert.Single(result.OutputPaths, p => p.Contains("_microphone"));
            using var systemReader = new WavReader(systemPath);
            using var micReader = new WavReader(micPath);

            double engineSeconds = latest!.Elapsed.TotalSeconds;
            Assert.InRange(systemReader.Duration.TotalSeconds, engineSeconds - 0.4, engineSeconds + 0.3);
            Assert.InRange(micReader.Duration.TotalSeconds, engineSeconds - 0.4, engineSeconds + 0.3);
            Assert.True(Math.Abs(systemReader.FrameCount - micReader.FrameCount) / 48.0 < 50,
                "System and microphone tracks must have the same length.");

            float[] system = systemReader.ReadAllForTests();
            float[] mic = micReader.ReadAllForTests();
            // Before the delayed audio arrives the file must be silence, and the real audio must stay at its capture time.
            Assert.True(TestAudio.AmplitudeAt(system.AsSpan(0, 48_000 * 2), 440) < 0.02, "System track had audio before the source produced anything.");
            Assert.True(TestAudio.AmplitudeAt(mic.AsSpan(0, 48_000 * 2), 220) < 0.02, "Microphone track had audio before the source produced anything.");
            ReadOnlySpan<float> systemAudio = system.AsSpan((int)(1.9 * 48_000) * 2, (int)(0.4 * 48_000) * 2);
            ReadOnlySpan<float> micAudio = mic.AsSpan((int)(1.9 * 48_000) * 2, (int)(0.4 * 48_000) * 2);
            Assert.InRange(TestAudio.AmplitudeAt(systemAudio, 440), 0.3, 0.5);
            Assert.InRange(TestAudio.AmplitudeAt(micAudio, 220), 0.3, 0.5);
        }
        finally
        {
            await engine.DisposeAsync();
        }
    }

    [Fact]
    public async Task MacA1_AllZeroBuffers_AreRecordedAsSilenceWithoutStoppingOrWarningOfLostAudio()
    {
        using var folder = new TempFolder();
        var backend = new FakeAudioCaptureBackend(new FakeBackendOptions(Silent: true));
        var engine = new RecordingEngine(backend, new AudioConversionService(), silenceSeconds: 10, zeroSignalSeconds: 10);
        var messages = new List<RecordingMessage>();
        engine.Message += messages.Add;
        RecordingStatus? latest = null;
        engine.StatusUpdated += s => latest = s;
        try
        {
            await engine.StartAsync(Request(folder.Path, OutputMode.Separate, RecordingFormat.Wav,
                new RecordingSourceRequest(RecordingSourceKind.System),
                new RecordingSourceRequest(RecordingSourceKind.Microphone)));
            await WaitUntilElapsedAsync(() => latest, 1.2, timeoutMilliseconds: 6_000);
            Assert.Equal(RecordingState.Recording, engine.State);
            RecordingResult result = await engine.StopAsync();

            Assert.True(result.Succeeded, result.Message);
            Assert.NotNull(latest);
            double engineSeconds = latest!.Elapsed.TotalSeconds;
            Assert.DoesNotContain(messages, m => m.Text.Contains("stopped", StringComparison.OrdinalIgnoreCase) || m.Text.Contains("recovered", StringComparison.OrdinalIgnoreCase));
            foreach (string path in result.OutputPaths)
            {
                using var reader = new WavReader(path);
                Assert.InRange(reader.Duration.TotalSeconds, engineSeconds - 0.35, engineSeconds + 0.35);
                float[] samples = reader.ReadAllForTests();
                Assert.All(samples, s => Assert.Equal(0f, s));
            }
        }
        finally
        {
            await engine.DisposeAsync();
        }
    }

    [Fact]
    public async Task MacA2_TapAndMicrophoneWithDifferentCaptureLatencies_AlignWithin50MsWithMicrophoneNotEarlier()
    {
        using var folder = new TempFolder();
        var backend = new FakeAudioCaptureBackend(new FakeBackendOptions(
            SystemToneHz: 440, MicrophoneToneHz: 220, Amplitude: 0.5,
            SystemPrebufferMilliseconds: 300, MicrophonePrebufferMilliseconds: 10,
            PulseIntervalMilliseconds: 500, PulseMilliseconds: 5));
        var engine = new RecordingEngine(backend, new AudioConversionService(), silenceSeconds: 10);
        try
        {
            await engine.StartAsync(Request(folder.Path, OutputMode.Separate, RecordingFormat.Wav,
                new RecordingSourceRequest(RecordingSourceKind.System),
                new RecordingSourceRequest(RecordingSourceKind.Microphone)));
            await Task.Delay(2300);
            RecordingResult result = await engine.StopAsync();

            Assert.True(result.Succeeded, result.Message);
            string systemPath = Assert.Single(result.OutputPaths, p => p.Contains("_system"));
            string micPath = Assert.Single(result.OutputPaths, p => p.Contains("_microphone"));

            static long FirstPulseFrame(string path)
            {
                using var reader = new WavReader(path);
                float[] samples = reader.ReadAllForTests();
                for (int frame = 0; frame < samples.Length / 2; frame++)
                {
                    if (Math.Abs(samples[frame * 2]) > 0.1f)
                        return frame;
                }
                return -1;
            }

            long systemOnset = FirstPulseFrame(systemPath);
            long micOnset = FirstPulseFrame(micPath);
            Assert.True(systemOnset >= 0, "System track has no pulse.");
            Assert.True(micOnset >= 0, "Microphone track has no pulse.");

            double offsetMs = (micOnset - systemOnset) / 48.0;
            Assert.True(Math.Abs(offsetMs) < 50, $"System and microphone pulses are {offsetMs:0.0} ms apart (system {systemOnset / 48.0:0} ms, mic {micOnset / 48.0:0} ms).");
            Assert.True(offsetMs >= -2, $"Microphone pulse ({micOnset / 48.0:0} ms) is earlier than the system pulse ({systemOnset / 48.0:0} ms).");
        }
        finally
        {
            await engine.DisposeAsync();
        }
    }

    [Fact]
    public async Task MacA1_SystemSourceSilentForTenSecondsWhileMicrophoneDeliversFromStart_ClockAndBothTracksCoverTheWholeRecording()
    {
        using var folder = new TempFolder();
        const int silentSeconds = 10;
        var backend = new FakeAudioCaptureBackend(new FakeBackendOptions(
            SystemToneHz: 440, MicrophoneToneHz: 220, Amplitude: 0.4,
            SystemStartBlocksMilliseconds: silentSeconds * 1000,
            PulseIntervalMilliseconds: 500, PulseMilliseconds: 5));
        var engine = new RecordingEngine(backend, new AudioConversionService(), silenceSeconds: 30);
        var messages = new List<RecordingMessage>();
        engine.Message += messages.Add;
        RecordingStatus? latest = null;
        engine.StatusUpdated += s => latest = s;
        try
        {
            long testStartTicks = System.Diagnostics.Stopwatch.GetTimestamp();
            await engine.StartAsync(Request(folder.Path, OutputMode.Separate, RecordingFormat.Wav,
                new RecordingSourceRequest(RecordingSourceKind.System),
                new RecordingSourceRequest(RecordingSourceKind.Microphone)));
            FakeAudioSource systemSource = Assert.Single(backend.CreatedSources, s => s.Kind == RecordingSourceKind.System);

            // The system source has produced nothing yet, but the clock must already run from Start.
            // The timeout ends before the 10 s silent phase does, so a frozen clock fails here.
            await WaitUntilElapsedAsync(() => latest, 1.2, timeoutMilliseconds: 6_000);
            Assert.Equal(RecordingState.Recording, engine.State);
            Assert.NotNull(latest);
            Assert.True(latest!.Elapsed.TotalSeconds >= 1.2, $"Elapsed was only {latest.Elapsed.TotalSeconds:0.00} s while the system source was silent.");
            Assert.False(systemSource.IsRunning, "The system source started before the silent phase ended.");

            await WaitUntilAsync(() => latest?.Elapsed.TotalSeconds >= silentSeconds + 10, timeoutMilliseconds: 20_000);
            Assert.True(systemSource.DeliveryStartedTicks > 0, "The system source never started delivering audio.");
            double expectedSystemPulseMs = silentSeconds * 1000.0 + 500.0;
            RecordingResult result = await engine.StopAsync();

            Assert.True(result.Succeeded, result.Message);
            Assert.DoesNotContain(messages, m => m.Text.Contains("stopped", StringComparison.OrdinalIgnoreCase) || m.Text.Contains("recovered", StringComparison.OrdinalIgnoreCase));
            string systemPath = Assert.Single(result.OutputPaths, p => p.Contains("_system"));
            string micPath = Assert.Single(result.OutputPaths, p => p.Contains("_microphone"));
            using var systemReader = new WavReader(systemPath);
            using var micReader = new WavReader(micPath);

            Assert.NotNull(latest);
            double engineSeconds = latest!.Elapsed.TotalSeconds;
            Assert.InRange(systemReader.Duration.TotalSeconds, engineSeconds - 0.35, engineSeconds + 0.35);
            Assert.InRange(micReader.Duration.TotalSeconds, engineSeconds - 0.35, engineSeconds + 0.35);
            Assert.True(Math.Abs(systemReader.FrameCount - micReader.FrameCount) / 48.0 < 50,
                $"System ({systemReader.Duration.TotalSeconds:0.000} s) and microphone ({micReader.Duration.TotalSeconds:0.000} s) tracks must have the same length.");

            float[] system = systemReader.ReadAllForTests();
            float[] mic = micReader.ReadAllForTests();
            static long FirstOnsetInFrameRange(float[] samples, int startFrame, int endFrame)
            {
                for (int frame = startFrame; frame < endFrame; frame++)
                {
                    if (Math.Abs(samples[frame * 2]) > 0.1f)
                        return frame;
                }
                return -1;
            }

            // The microphone delivered from Start, so it must contain the first ten seconds (its first pulse is at 0.5 s).
            long micFirstOnset = FirstOnsetInFrameRange(mic, 0, silentSeconds * 48_000);
            Assert.True(micFirstOnset >= 48_000 / 2 && micFirstOnset < 48_000 * 0.6, $"Microphone first onset was at {micFirstOnset / 48.0:0} ms, expected about 500 ms.");

            // The system track is silence for the first ten seconds, then carries its pulses from 10.5 s on.
            long systemLeadingOnset = FirstOnsetInFrameRange(system, 0, silentSeconds * 48_000 - 1_000);
            Assert.Equal(-1, systemLeadingOnset);
            int windowStart = (int)Math.Max(0, (expectedSystemPulseMs - 150) * 48);
            int windowEnd = (int)Math.Min(Math.Min(system.Length, mic.Length) / 2, (expectedSystemPulseMs + 150) * 48);
            long systemOnsetAtTen = FirstOnsetInFrameRange(system, windowStart, windowEnd);
            long micOnsetAtTen = FirstOnsetInFrameRange(mic, windowStart, windowEnd);
            long diagnosticOnset = FirstOnsetInFrameRange(system, 8 * 48_000, 15 * 48_000);
            Assert.True(systemOnsetAtTen >= 0, $"System track had no pulse near {expectedSystemPulseMs:0} ms (first onset after 8 s at {diagnosticOnset / 48.0:0} ms).");
            Assert.True(micOnsetAtTen >= 0, "Microphone track had no pulse near the system pulse.");
            double offsetMs = (micOnsetAtTen - systemOnsetAtTen) / 48.0;
            Assert.True(Math.Abs(offsetMs) < 50, $"System and microphone pulses near {expectedSystemPulseMs:0} ms are {offsetMs:0.0} ms apart (system {systemOnsetAtTen / 48.0:0} ms, mic {micOnsetAtTen / 48.0:0} ms).");
        }
        finally
        {
            await engine.DisposeAsync();
        }
    }

    [Fact]
    public async Task MacA1_StopWhileSystemSourceStartIsStillBlocked_StopsPromptlyAndStopsTheSourceOnceStartReturns()
    {
        using var folder = new TempFolder();
        var backend = new FakeAudioCaptureBackend(new FakeBackendOptions(
            SystemToneHz: 440, MicrophoneToneHz: 220, Amplitude: 0.4,
            SystemStartBlocksMilliseconds: 4_000));
        var engine = new RecordingEngine(backend, new AudioConversionService(), silenceSeconds: 30);
        RecordingStatus? latest = null;
        engine.StatusUpdated += s => latest = s;
        try
        {
            await engine.StartAsync(Request(folder.Path, OutputMode.Separate, RecordingFormat.Wav,
                new RecordingSourceRequest(RecordingSourceKind.System),
                new RecordingSourceRequest(RecordingSourceKind.Microphone)));
            FakeAudioSource systemSource = Assert.Single(backend.CreatedSources, s => s.Kind == RecordingSourceKind.System);

            // The timeout ends before the 4 s blocked Start returns, so a frozen clock fails here.
            await WaitUntilElapsedAsync(() => latest, 0.7, timeoutMilliseconds: 2_500);
            Assert.False(systemSource.IsRunning);
            Assert.True(latest?.Elapsed.TotalSeconds >= 0.7, $"Elapsed was only {latest?.Elapsed.TotalSeconds:0.00} s.");
            var stopwatch = System.Diagnostics.Stopwatch.StartNew();
            RecordingResult result = await engine.StopAsync();
            stopwatch.Stop();

            Assert.True(result.Succeeded, result.Message);
            Assert.True(stopwatch.Elapsed.TotalSeconds < 2.5, $"Stop waited {stopwatch.Elapsed.TotalSeconds:0.00} s for the source whose Start had not returned.");
            string micPath = Assert.Single(result.OutputPaths, p => p.Contains("_microphone"));
            using var micReader = new WavReader(micPath);
            double engineSeconds = latest?.Elapsed.TotalSeconds ?? 0;
            Assert.InRange(micReader.Duration.TotalSeconds, engineSeconds - 0.35, engineSeconds + 0.35);

            Assert.Equal(0, systemSource.StopCount);
            Assert.Equal(0, systemSource.DisposeCount);

            // The start thread returns when audio would begin; it must then stop and dispose the source.
            await WaitUntilAsync(() => systemSource.StopCount >= 1, timeoutMilliseconds: 5_000);
            await WaitUntilAsync(() => systemSource.DisposeCount == 1, timeoutMilliseconds: 2_000);
        }
        finally
        {
            await engine.DisposeAsync();
        }
    }

    [Fact]
    public async Task DisposeAsync_DuringRecording_LeavesInProgressFilesForCrashRepair()
    {
        using var folder = new TempFolder();
        var backend = new FakeAudioCaptureBackend(new FakeBackendOptions(SystemToneHz: 440, MicrophoneToneHz: 220, Amplitude: 0.4));
        var engine = new RecordingEngine(backend, new AudioConversionService());
        await engine.StartAsync(Request(folder.Path, OutputMode.Separate, RecordingFormat.Wav,
            new RecordingSourceRequest(RecordingSourceKind.System),
            new RecordingSourceRequest(RecordingSourceKind.Microphone)));
        await WaitUntilAsync(() => Directory.GetFiles(folder.Path).Count(f => new FileInfo(f).Length > 2000) >= 2, 5_000);

        // App exit without an explicit Stop (crash, kill, OS termination) must not finalize or delete
        // the in-progress recording; it stays pending so the next launch can repair it.
        await engine.DisposeAsync();

        var store = new TezaSoe.SystemAudioRecording.Core.Recovery.PendingRecordingStore(folder.Path);
        var pending = Assert.Single(store.LoadAll());
        Assert.Equal(2, pending.Manifest.Tracks.Count);
        foreach (var track in pending.Manifest.Tracks)
        {
            string path = Path.Combine(folder.Path, Path.GetFileName(track.TempFileName));
            Assert.True(File.Exists(path), $"In-progress track file missing after shutdown: {path}");
            Assert.True(new FileInfo(path).Length > 2000, $"In-progress track file was not flushed: {path}");
        }

        var recovery = await new TezaSoe.SystemAudioRecording.Core.Recovery.RecoveryService()
            .RecoverPendingAsync(folder.Path, new AudioConversionService());
        Assert.Empty(recovery.Errors);
        Assert.Single(recovery.Recovered);
    }

    [Fact]
    public async Task PulsedAudio_KeepsSystemMeterVisibleBetweenPulses()
    {
        using var folder = new TempFolder();
        var backend = new FakeAudioCaptureBackend(new FakeBackendOptions(
            Amplitude: 0.5,
            PulseIntervalMilliseconds: 500,
            PulseMilliseconds: 5));
        var engine = new RecordingEngine(backend, new AudioConversionService());
        var statuses = new List<RecordingStatus>();
        engine.StatusUpdated += status => { lock (statuses) statuses.Add(status); };
        try
        {
            await engine.StartAsync(Request(folder.Path, OutputMode.Separate, RecordingFormat.Wav,
                new RecordingSourceRequest(RecordingSourceKind.System)));
            await WaitUntilAsync(() =>
            {
                lock (statuses)
                {
                    RecordingStatus? last = statuses.LastOrDefault();
                    return last is not null && last.Tracks.Any(t => !t.IsSilent);
                }
            }, 3_000);
            int firstActiveIndex;
            double firstActiveElapsed;
            lock (statuses)
            {
                List<RecordingStatus> recording = statuses.Where(s => s.State == RecordingState.Recording).ToList();
                firstActiveIndex = recording.FindIndex(s => s.Tracks.Any(t => !t.IsSilent));
                Assert.True(firstActiveIndex >= 0);
                firstActiveElapsed = recording[firstActiveIndex].Elapsed.TotalSeconds;
            }
            await WaitUntilAsync(() =>
            {
                lock (statuses)
                {
                    List<RecordingStatus> since = statuses
                        .Where(s => s.State == RecordingState.Recording)
                        .Skip(firstActiveIndex)
                        .ToList();
                    return since.Count >= 5
                        && since[^1].Elapsed.TotalSeconds - firstActiveElapsed >= 1.2;
                }
            }, 10_000);
            await engine.StopAsync();

            List<TrackStatus> samples;
            lock (statuses)
                samples = statuses.Where(s => s.State == RecordingState.Recording).Select(s => s.Tracks.Single()).ToList();
            int firstActive = samples.FindIndex(t => !t.IsSilent);
            Assert.True(firstActive >= 0, "No active status was published for the pulsed source.");
            List<TrackStatus> afterActive = samples.Skip(firstActive).ToList();
            Assert.True(afterActive.Count >= 5, $"Only {afterActive.Count} statuses after activation.");
            Assert.All(afterActive, t => Assert.False(t.IsSilent, $"Meter reported Silent at level {t.Level.Peak:0.0000}."));
            Assert.All(afterActive, t => Assert.True(t.Level.Peak > 0.001f, $"Peak {t.Level.Peak:0.0000} fell to zero between pulses."));
        }
        finally
        {
            await engine.DisposeAsync();
        }
    }

    [Fact]
    public async Task PulsedAudio_SystemFirstDeliveryDelayed200Ms_PulsesStayWithin50Ms()
    {
        using var folder = new TempFolder();
        var backend = new FakeAudioCaptureBackend(new FakeBackendOptions(
            SystemToneHz: 440, MicrophoneToneHz: 220, Amplitude: 0.5,
            SystemFirstDeliveryDelayMilliseconds: 200,
            PulseIntervalMilliseconds: 500, PulseMilliseconds: 5));
        var engine = new RecordingEngine(backend, new AudioConversionService(), silenceSeconds: 30);
        try
        {
            await engine.StartAsync(Request(folder.Path, OutputMode.Separate, RecordingFormat.Wav,
                new RecordingSourceRequest(RecordingSourceKind.System),
                new RecordingSourceRequest(RecordingSourceKind.Microphone)));
            await Task.Delay(1_800);
            RecordingResult result = await engine.StopAsync();

            Assert.True(result.Succeeded, result.Message);
            string systemPath = Assert.Single(result.OutputPaths, p => p.Contains("_system"));
            string micPath = Assert.Single(result.OutputPaths, p => p.Contains("_microphone"));

            static List<long> PulseOnsetFrames(string path)
            {
                using var reader = new WavReader(path);
                float[] samples = reader.ReadAllForTests();
                var onsets = new List<long>();
                for (int frame = 0; frame < samples.Length / 2; frame++)
                {
                    if (Math.Abs(samples[frame * 2]) <= 0.1f)
                        continue;
                    if (onsets.Count == 0 || frame - onsets[^1] > 48 * 100)
                        onsets.Add(frame);
                }
                return onsets;
            }

            List<long> systemOnsets = PulseOnsetFrames(systemPath);
            List<long> micOnsets = PulseOnsetFrames(micPath);
            Assert.NotEmpty(systemOnsets);
            Assert.NotEmpty(micOnsets);
            foreach (long systemOnset in systemOnsets)
            {
                long nearest = micOnsets.Min(o => Math.Abs(o - systemOnset));
                double offsetMs = nearest / 48.0;
                Assert.True(offsetMs < 50, $"System pulse at {systemOnset / 48.0:0} ms has no microphone pulse within 50 ms (nearest {offsetMs:0.0} ms away).");
            }
        }
        finally
        {
            await engine.DisposeAsync();
        }
    }

    [Fact]
    public async Task PulsedAudio_MeterKeepsRealRmsSeparateFromDecayedPeak()
    {
        using var folder = new TempFolder();
        var backend = new FakeAudioCaptureBackend(new FakeBackendOptions(
            Amplitude: 0.5,
            PulseIntervalMilliseconds: 500,
            PulseMilliseconds: 5));
        var engine = new RecordingEngine(backend, new AudioConversionService());
        var statuses = new List<RecordingStatus>();
        engine.StatusUpdated += status => { lock (statuses) statuses.Add(status); };
        try
        {
            await engine.StartAsync(Request(folder.Path, OutputMode.Separate, RecordingFormat.Wav,
                new RecordingSourceRequest(RecordingSourceKind.System)));
            await WaitUntilAsync(() =>
            {
                lock (statuses)
                {
                    RecordingStatus? last = statuses.LastOrDefault();
                    return last is not null && last.Tracks.Any(t => !t.IsSilent);
                }
            }, 3_000);
            await Task.Delay(1_500);
            await engine.StopAsync();

            List<TrackStatus> samples;
            lock (statuses)
                samples = statuses.Where(s => s.State == RecordingState.Recording).Select(s => s.Tracks.Single()).ToList();
            Assert.All(samples, t => Assert.True(t.Level.Rms <= t.Level.Peak + 0.0001f, $"Rms {t.Level.Rms:0.0000} exceeded peak {t.Level.Peak:0.0000}."));
            Assert.Contains(samples, t => t.Level.Peak > 0.001f && t.Level.Rms < 0.001f);
        }
        finally
        {
            await engine.DisposeAsync();
        }
    }

    [Fact]
    public async Task MicrophoneStartBlocking_DoesNotFreezeClock_StartsSystemWithinTimeout_StopsPromptly_AndKeepsFullLengthTracks()
    {
        using var folder = new TempFolder();
        var backend = new FakeAudioCaptureBackend(new FakeBackendOptions(
            SystemToneHz: 440, MicrophoneToneHz: 220, Amplitude: 0.4,
            MicrophoneStartBlocksMilliseconds: 3_000));
        var engine = new RecordingEngine(backend, new AudioConversionService(), silenceSeconds: 30);
        RecordingStatus? latest = null;
        engine.StatusUpdated += s => latest = s;
        try
        {
            await engine.StartAsync(Request(folder.Path, OutputMode.Separate, RecordingFormat.Wav,
                new RecordingSourceRequest(RecordingSourceKind.System),
                new RecordingSourceRequest(RecordingSourceKind.Microphone)));
            FakeAudioSource systemSource = Assert.Single(backend.CreatedSources, s => s.Kind == RecordingSourceKind.System);
            FakeAudioSource micSource = Assert.Single(backend.CreatedSources, s => s.Kind == RecordingSourceKind.Microphone);

            // The timeout ends before the 3 s blocked Start returns, so a frozen clock fails here.
            await WaitUntilElapsedAsync(() => latest, 1.2, timeoutMilliseconds: 2_500);
            Assert.True(latest is not null && latest.Elapsed.TotalSeconds >= 1.2, $"Elapsed was only {latest?.Elapsed.TotalSeconds:0.00} s while microphone Start was blocked.");
            Assert.False(micSource.IsRunning, "Microphone Start returned before the clock reached the minimum.");
            Assert.True(systemSource.IsRunning, "The system source did not start within the microphone start timeout.");

            var stopwatch = System.Diagnostics.Stopwatch.StartNew();
            RecordingResult result = await engine.StopAsync();
            stopwatch.Stop();

            Assert.True(result.Succeeded, result.Message);
            Assert.True(stopwatch.Elapsed.TotalSeconds < 1.5, $"Stop waited {stopwatch.Elapsed.TotalSeconds:0.00} s while microphone Start was blocked.");
            string systemPath = Assert.Single(result.OutputPaths, p => p.Contains("_system"));
            string micPath = Assert.Single(result.OutputPaths, p => p.Contains("_microphone"));
            using var systemReader = new WavReader(systemPath);
            using var micReader = new WavReader(micPath);
            double recordedSeconds = latest?.Elapsed.TotalSeconds ?? 0;
            Assert.InRange(systemReader.Duration.TotalSeconds, recordedSeconds - 0.3, recordedSeconds + 0.3);
            Assert.InRange(micReader.Duration.TotalSeconds, recordedSeconds - 0.3, recordedSeconds + 0.3);
            Assert.True(Math.Abs(systemReader.FrameCount - micReader.FrameCount) / 48.0 < 50,
                $"System ({systemReader.Duration.TotalSeconds:0.000} s) and microphone ({micReader.Duration.TotalSeconds:0.000} s) tracks must have the same length.");

            await WaitUntilAsync(() => micSource.StopCount >= 1, timeoutMilliseconds: 5_000);
            await WaitUntilAsync(() => micSource.DisposeCount == 1, timeoutMilliseconds: 2_000);
        }
        finally
        {
            await engine.DisposeAsync();
        }
    }

    [Fact]
    public async Task MicrophoneStartsBeforeSystemTapStart()
    {
        using var folder = new TempFolder();
        var order = new System.Collections.Concurrent.ConcurrentQueue<RecordingSourceKind>();
        bool microphoneStartFinished = false;
        bool systemEnteredAfterMicrophone = false;
        var options = new FakeBackendOptions(
            SystemStartBlocksMilliseconds: 100,
            OnStartEntered: kind =>
            {
                if (kind == RecordingSourceKind.Microphone)
                {
                    Thread.Sleep(100);
                    microphoneStartFinished = true;
                }
                else if (kind == RecordingSourceKind.System)
                {
                    systemEnteredAfterMicrophone = microphoneStartFinished;
                }
            },
            StartOrder: order);
        var backend = new FakeAudioCaptureBackend(options);
        var engine = new RecordingEngine(backend, new AudioConversionService());
        try
        {
            await engine.StartAsync(Request(folder.Path, OutputMode.Separate, RecordingFormat.Wav,
                new RecordingSourceRequest(RecordingSourceKind.System),
                new RecordingSourceRequest(RecordingSourceKind.Microphone)));
            await WaitUntilAsync(() => order.Count >= 2);
            await engine.StopAsync();

            Assert.Equal(2, order.Count);
            Assert.Equal(RecordingSourceKind.Microphone, order.First());
            Assert.True(systemEnteredAfterMicrophone,
                "The system tap start was entered before the microphone start returned.");
        }
        finally
        {
            await engine.DisposeAsync();
        }
    }
}

[CollectionDefinition("EngineThreadPool", DisableParallelization = true)]
public sealed class EngineThreadPoolCollection
{
}

[Collection("EngineThreadPool")]
public sealed class RecordingEngineThreadPoolTests
{
    [Fact]
    public void Blocked_thread_pool_does_not_stall_worker_or_delay_wav_completion()
    {
        using var folder = new TempFolder();
        var backend = new FakeAudioCaptureBackend(new FakeBackendOptions(SystemToneHz: 440, MicrophoneToneHz: 220, Amplitude: 0.4));
        var engine = new RecordingEngine(backend, new AudioConversionService());
        RecordingStatus? latestStatus = null;
        long completedTicks = 0;
        engine.StatusUpdated += status => Volatile.Write(ref latestStatus, status);
        engine.Completed += _ => Interlocked.Exchange(ref completedTicks, Stopwatch.GetTimestamp());
        var release = new ManualResetEventSlim(false);
        var started = new CountdownEvent(0);
        var finished = new CountdownEvent(0);
        int blockers = Environment.ProcessorCount + 2;
        ThreadPool.GetMinThreads(out int oldMinWorker, out int oldMinIo);
        ThreadPool.GetMaxThreads(out int oldMaxWorker, out int oldMaxIo);
        int restrictedWorkerThreads = blockers + (Thread.CurrentThread.IsThreadPoolThread ? 1 : 0);
        try
        {
            engine.StartAsync(new RecordingRequest(
                folder.Path, OutputMode.Separate, RecordingFormat.Wav,
                AppConstants.DefaultMp3BitrateKbps, AppConstants.DefaultOpusBitrateKbps,
                new RecordingSourceRequest[]
                {
                    new(RecordingSourceKind.System),
                    new(RecordingSourceKind.Microphone),
                })).GetAwaiter().GetResult();

            long waitDeadline = Stopwatch.GetTimestamp() + Stopwatch.Frequency;
            while ((Volatile.Read(ref latestStatus)?.Elapsed.TotalSeconds ?? 0) < 0.4 && Stopwatch.GetTimestamp() < waitDeadline)
                Thread.Sleep(10);
            RecordingStatus before = Volatile.Read(ref latestStatus) ?? throw new TimeoutException("No status was published before blocking the pool.");

            ThreadPool.SetMinThreads(restrictedWorkerThreads, oldMinIo);
            ThreadPool.SetMaxThreads(restrictedWorkerThreads, oldMaxIo);
            started = new CountdownEvent(blockers);
            finished = new CountdownEvent(blockers);
            for (int i = 0; i < blockers; i++)
            {
                ThreadPool.QueueUserWorkItem(_ =>
                {
                    started.Signal();
                    release.Wait();
                    finished.Signal();
                });
            }
            Assert.True(started.Wait(TimeSpan.FromSeconds(3)), "The pool blockers did not start.");
            Thread.Sleep(3000);
            RecordingStatus during = Volatile.Read(ref latestStatus) ?? throw new TimeoutException("No status was published while the pool was blocked.");

            Assert.True(during.Elapsed - before.Elapsed >= TimeSpan.FromSeconds(2.5),
                $"Elapsed advanced only {(during.Elapsed - before.Elapsed).TotalSeconds:0.00} s while the pool was blocked for 3 s.");
            Assert.Equal(0, during.DroppedFrames);

            long stopTicks = Stopwatch.GetTimestamp();
            Task<RecordingResult> stopTask = engine.StopAsync();
            long completedDeadline = Stopwatch.GetTimestamp() + (long)(Stopwatch.Frequency * 1.5);
            while (Volatile.Read(ref completedTicks) == 0 && Stopwatch.GetTimestamp() < completedDeadline)
                Thread.Sleep(5);
            double completedAfterStopMs = (Volatile.Read(ref completedTicks) - stopTicks) * 1000.0 / Stopwatch.Frequency;
            release.Set();
            RecordingResult result = stopTask.GetAwaiter().GetResult();

            Assert.True(Volatile.Read(ref completedTicks) != 0, "Completed was not raised within 1.5 s after Stop.");
            Assert.True(completedAfterStopMs <= 1500, $"Completed was raised {completedAfterStopMs:0} ms after Stop.");
            Assert.True(result.Succeeded, result.Message);
        }
        finally
        {
            release.Set();
            try { finished.Wait(TimeSpan.FromSeconds(2)); } catch { }
            started.Dispose();
            finished.Dispose();
            release.Dispose();
            ThreadPool.SetMaxThreads(oldMaxWorker, oldMaxIo);
            ThreadPool.SetMinThreads(oldMinWorker, oldMinIo);
            engine.DisposeAsync().AsTask().GetAwaiter().GetResult();
        }
    }
}
