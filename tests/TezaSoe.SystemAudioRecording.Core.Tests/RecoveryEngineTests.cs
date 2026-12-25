using System.Diagnostics;
using TezaSoe.SystemAudioRecording.Core.Audio;
using TezaSoe.SystemAudioRecording.Core.Conversion;
using TezaSoe.SystemAudioRecording.Core.Models;
using TezaSoe.SystemAudioRecording.Core.Recording;
using Xunit;

namespace TezaSoe.SystemAudioRecording.Core.Tests;

public class RecoveryEngineTests
{
    private const int OutputRate = 48_000;
    private const int BlockMs = 10;
    private const int TimelineMs = 1_500;
    private const int FirstPulseMs = 500;
    private const int PulseIntervalMs = 300;
    private const int PulseMs = 70;
    private const double PulseAmplitude = 0.4;
    private static readonly int[] AllPulseMs = { 500, 800, 1_100, 1_400 };

    private static RecordingRequest Request(string folder, params RecordingSourceRequest[] sources) =>
        new(folder, OutputMode.Separate, RecordingFormat.Wav, AppConstants.DefaultMp3BitrateKbps, AppConstants.DefaultOpusBitrateKbps, sources);

    private static async Task WaitUntilAsync(Func<bool> condition, int timeoutMilliseconds = 5_000)
    {
        long deadline = Environment.TickCount64 + timeoutMilliseconds;
        while (!condition())
        {
            if (Environment.TickCount64 > deadline)
                throw new TimeoutException("Condition was not met in time.");
            await Task.Delay(10);
        }
    }

    private static FakeBackendOptions PulseOptions() => new(
        SystemToneHz: 440,
        MicrophoneToneHz: 220,
        Amplitude: 0.4,
        PulseIntervalMilliseconds: 300,
        PulseMilliseconds: 70);

    private static Task WaitForSourcesDeliveredAsync(FakeAudioCaptureBackend backend) =>
        WaitUntilAsync(() => backend.CreatedSources.Count == 2 && backend.CreatedSources.All(s => s.IsRunning && s.DeliveryStartedTicks != 0));

    private static double ToneAmplitudeAtPulse(float[] stereo, double frequency, int onsetFrame)
    {
        int frames = stereo.Length / 2;
        if (onsetFrame < 0 || onsetFrame >= frames)
            return 0;
        int length = Math.Min((int)(0.04 * 48_000), frames - onsetFrame) * 2;
        return TestAudio.AmplitudeAt(stereo.AsSpan(onsetFrame * 2, length), frequency);
    }

    private static double MaxAbsInWindow(float[] stereo, int startFrame, int frameCount)
    {
        int frames = stereo.Length / 2;
        int start = Math.Clamp(startFrame, 0, frames);
        int end = Math.Clamp(startFrame + frameCount, start, frames);
        if (end <= start)
            return 0;
        return TestAudio.MaxAbs(stereo.AsSpan(start * 2, (end - start) * 2));
    }

    private static long MsToTicks(double milliseconds) =>
        (long)Math.Round(milliseconds * Stopwatch.Frequency / 1000.0);

    private static int FindPulseOnsetNear(float[] stereo, double expectedMs, double searchRadiusMs = 120, double threshold = 0.08)
    {
        int frames = stereo.Length / 2;
        int expectedFrame = (int)Math.Round(expectedMs * OutputRate / 1000.0);
        int searchFrames = (int)Math.Round(searchRadiusMs * OutputRate / 1000.0);
        int start = Math.Max(0, expectedFrame - searchFrames);
        int end = Math.Min(frames - 1, expectedFrame + searchFrames);
        for (int i = start; i <= end; i++)
        {
            if (Math.Abs(stereo[i * 2]) > threshold)
                return i;
        }
        return -1;
    }

    private static void AssertExpectedPulses(float[] stereo, string track, double toneHz, params int[] expectedMs)
    {
        foreach (int ms in expectedMs)
        {
            int onset = FindPulseOnsetNear(stereo, ms);
            Assert.True(onset >= 0, $"{track} has no pulse near the expected absolute position {ms} ms.");
            double actualMs = onset / (double)OutputRate * 1000.0;
            Assert.True(Math.Abs(actualMs - ms) <= 50,
                $"{track} pulse expected at {ms} ms was found at {actualMs:0.0} ms.");
            Assert.InRange(ToneAmplitudeAtPulse(stereo, toneHz, onset), 0.25, 0.5);
        }
    }

    private static void AssertSilence(float[] stereo, string track, int startMs, int endMs)
    {
        double max = MaxAbsInWindow(stereo, startMs * OutputRate / 1000, (endMs - startMs) * OutputRate / 1000);
        Assert.True(max < 0.05, $"{track} must be silent from {startMs} to {endMs} ms, but max amplitude was {max:0.000}.");
    }

    private static void AssertTrackLengths(WavReader systemReader, WavReader micReader)
    {
        double lengthDifferenceMs = Math.Abs(systemReader.FrameCount - micReader.FrameCount) / 48.0;
        Assert.True(lengthDifferenceMs < 50, $"Tracks differ by {lengthDifferenceMs:0.0} ms.");
        Assert.InRange(systemReader.Duration.TotalSeconds, 0.9, 1.8);
        Assert.InRange(micReader.Duration.TotalSeconds, 0.9, 1.8);
    }

    private static List<ScriptedBlock> BuildScriptedTrack(
        double frequency,
        (int StartMs, int EndMs)[] outages,
        int? rateChangeMs = null,
        int? channelsChangeMs = null,
        (int AtMs, SourceFault Fault)[]? faultEvents = null)
    {
        var blocks = new List<ScriptedBlock>();
        var events = faultEvents ?? Array.Empty<(int AtMs, SourceFault Fault)>();
        bool[] emitted = new bool[events.Length];
        long firstFrame = 0;
        for (int tMs = 0; tMs < TimelineMs; tMs += BlockMs)
        {
            if (outages.Any(o => tMs >= o.StartMs && tMs < o.EndMs))
                continue;

            int sampleRate = rateChangeMs.HasValue && tMs >= rateChangeMs.Value ? 44_100 : 48_000;
            int channels = channelsChangeMs.HasValue && tMs >= channelsChangeMs.Value ? 1 : 2;
            int frames = sampleRate * BlockMs / 1000;
            float[] samples = new float[frames * channels];
            for (int i = 0; i < frames; i++)
            {
                double captureMs = tMs + i * 1000.0 / sampleRate;
                if (captureMs < FirstPulseMs)
                    continue;
                double phaseMs = (captureMs - FirstPulseMs) % PulseIntervalMs;
                if (phaseMs >= PulseMs)
                    continue;
                float value = (float)(Math.Sin(2 * Math.PI * frequency * captureMs / 1000.0) * PulseAmplitude);
                for (int c = 0; c < channels; c++)
                    samples[i * channels + c] = value;
            }

            var faults = new List<SourceFault>();
            for (int i = 0; i < events.Length; i++)
            {
                if (!emitted[i] && events[i].AtMs <= tMs)
                {
                    faults.Add(events[i].Fault);
                    emitted[i] = true;
                }
            }
            blocks.Add(new ScriptedBlock(samples, sampleRate, channels, firstFrame, MsToTicks(tMs), faults));
            firstFrame += frames;
        }
        return blocks;
    }

    private static async Task<(RecordingResult Result, List<RecordingMessage> Messages)> RunScriptedAsync(
        TempFolder folder,
        ScriptedAudioCaptureBackend backend)
    {
        var engine = new RecordingEngine(backend, new AudioConversionService());
        var messages = new List<RecordingMessage>();
        engine.Message += messages.Add;
        try
        {
            await engine.StartAsync(Request(folder.Path,
                new RecordingSourceRequest(RecordingSourceKind.System),
                new RecordingSourceRequest(RecordingSourceKind.Microphone)));
            await WaitUntilAsync(() => backend.DeliveredCount == 2);
            RecordingResult result = await engine.StopAsync();
            return (result, messages);
        }
        finally
        {
            await engine.DisposeAsync();
        }
    }

    [Fact]
    public async Task TapRecreateFailures_RecordingSurvives_FilesFullLength_AndAlignedAfterRecovery()
    {
        using var folder = new TempFolder();
        var recreateFaults = Enumerable.Range(1, 4)
            .Select(i => new SourceFault(
                FaultKind.DeviceChanged,
                $"System audio tap recreate attempt {i} failed (fake); retrying while the recording continues.",
                false))
            .ToArray();
        var backend = new ScriptedAudioCaptureBackend(
            BuildScriptedTrack(440, new[] { (600, 750) },
                faultEvents: recreateFaults.Select(f => (600, f)).ToArray()),
            BuildScriptedTrack(220, Array.Empty<(int, int)>()));

        (RecordingResult result, List<RecordingMessage> messages) = await RunScriptedAsync(folder, backend);

        Assert.True(result.Succeeded, result.Message);
        Assert.Equal(4, messages.Count(m => m.Text.Contains("tap recreate attempt", StringComparison.Ordinal)));
        string systemPath = Assert.Single(result.OutputPaths, p => p.Contains("_system"));
        string micPath = Assert.Single(result.OutputPaths, p => p.Contains("_microphone"));
        using var systemReader = new WavReader(systemPath);
        using var micReader = new WavReader(micPath);
        AssertTrackLengths(systemReader, micReader);

        float[] system = systemReader.ReadAllForTests();
        float[] mic = micReader.ReadAllForTests();
        AssertExpectedPulses(system, "system", 440, AllPulseMs);
        AssertExpectedPulses(mic, "microphone", 220, AllPulseMs);
        AssertSilence(system, "system", 600, 750);
    }

    [Fact]
    public async Task SourceDisappearAndReturn_RecordingSurvives_AndFillsSilenceAtRightPosition()
    {
        using var folder = new TempFolder();
        var backend = new ScriptedAudioCaptureBackend(
            BuildScriptedTrack(440, new[] { (250, 650) }),
            BuildScriptedTrack(220, Array.Empty<(int, int)>()));

        (RecordingResult result, _) = await RunScriptedAsync(folder, backend);

        Assert.True(result.Succeeded, result.Message);
        string systemPath = Assert.Single(result.OutputPaths, p => p.Contains("_system"));
        string micPath = Assert.Single(result.OutputPaths, p => p.Contains("_microphone"));
        using var systemReader = new WavReader(systemPath);
        using var micReader = new WavReader(micPath);
        AssertTrackLengths(systemReader, micReader);

        float[] system = systemReader.ReadAllForTests();
        float[] mic = micReader.ReadAllForTests();
        AssertExpectedPulses(system, "system", 440, 800, 1_100, 1_400);
        AssertExpectedPulses(mic, "microphone", 220, AllPulseMs);
        AssertSilence(system, "system", 250, 650);
    }

    [Fact]
    public async Task SampleRateChangeMidRecording_ResetsResamplerAndDrift_AndStaysAligned()
    {
        using var folder = new TempFolder();
        var backend = new ScriptedAudioCaptureBackend(
            BuildScriptedTrack(440, Array.Empty<(int, int)>(), rateChangeMs: 300),
            BuildScriptedTrack(220, Array.Empty<(int, int)>()));

        (RecordingResult result, _) = await RunScriptedAsync(folder, backend);

        Assert.True(result.Succeeded, result.Message);
        string systemPath = Assert.Single(result.OutputPaths, p => p.Contains("_system"));
        string micPath = Assert.Single(result.OutputPaths, p => p.Contains("_microphone"));
        using var systemReader = new WavReader(systemPath);
        using var micReader = new WavReader(micPath);
        AssertTrackLengths(systemReader, micReader);

        float[] system = systemReader.ReadAllForTests();
        float[] mic = micReader.ReadAllForTests();
        AssertExpectedPulses(system, "system", 440, AllPulseMs);
        AssertExpectedPulses(mic, "microphone", 220, AllPulseMs);
    }

    [Fact]
    public async Task MicrophoneFallback_PreservesAlignment_AndEmitsSingleMessage()
    {
        using var folder = new TempFolder();
        const string fallbackName = "Built-in Microphone";
        var fallbackFault = new SourceFault(
            FaultKind.DeviceChanged,
            $"The selected microphone is no longer available. Recording continues with \"{fallbackName}\".",
            false);
        var backend = new ScriptedAudioCaptureBackend(
            BuildScriptedTrack(440, Array.Empty<(int, int)>()),
            BuildScriptedTrack(220, new[] { (250, 450) }, rateChangeMs: 450, channelsChangeMs: 450,
                faultEvents: new[] { (250, fallbackFault) }));

        (RecordingResult result, List<RecordingMessage> messages) = await RunScriptedAsync(folder, backend);

        Assert.True(result.Succeeded, result.Message);
        int fallbackMessages = messages.Count(m => m.Text.Contains("Built-in Microphone", StringComparison.Ordinal));
        Assert.Equal(1, fallbackMessages);
        string systemPath = Assert.Single(result.OutputPaths, p => p.Contains("_system"));
        string micPath = Assert.Single(result.OutputPaths, p => p.Contains("_microphone"));
        using var systemReader = new WavReader(systemPath);
        using var micReader = new WavReader(micPath);
        AssertTrackLengths(systemReader, micReader);

        float[] system = systemReader.ReadAllForTests();
        float[] mic = micReader.ReadAllForTests();
        AssertExpectedPulses(system, "system", 440, AllPulseMs);
        AssertExpectedPulses(mic, "microphone", 220, AllPulseMs);
        AssertSilence(mic, "microphone", 250, 450);
    }

    [Fact]
    public async Task StopDuringRecreate_ReturnsPromptly()
    {
        using var folder = new TempFolder();
        var backend = new FakeAudioCaptureBackend(PulseOptions());
        var engine = new RecordingEngine(backend, new AudioConversionService());
        try
        {
            await engine.StartAsync(Request(folder.Path,
                new RecordingSourceRequest(RecordingSourceKind.System),
                new RecordingSourceRequest(RecordingSourceKind.Microphone)));
            await WaitForSourcesDeliveredAsync(backend);
            FakeAudioSource systemSource = backend.CreatedSources.Single(s => s.Kind == RecordingSourceKind.System);
            systemSource.SimulateRecreateFailures(50, 200);
            await Task.Delay(150);
            var timer = Stopwatch.StartNew();
            RecordingResult result = await engine.StopAsync();
            timer.Stop();
            Assert.True(result.Succeeded, result.Message);
            Assert.True(timer.Elapsed < TimeSpan.FromSeconds(2), $"Stop during recreate took {timer.Elapsed.TotalSeconds:0.00} s.");
        }
        finally
        {
            await engine.DisposeAsync();
        }
    }

    private readonly record struct ScriptedBlock(
        float[] Samples,
        int SampleRate,
        int Channels,
        long FirstFrame,
        long OffsetTicks,
        IReadOnlyList<SourceFault> Faults);

    private sealed class ScriptedAudioCaptureBackend : IAudioCaptureBackend
    {
        // Far enough ahead of the engine's start anchor that TimelineAligner rebases to the
        // scripted first timestamp, so wall-clock startup latency cannot shift the track.
        private readonly long _baseTicks = Stopwatch.GetTimestamp() + Stopwatch.Frequency * 60;
        private readonly IReadOnlyList<ScriptedBlock> _systemBlocks;
        private readonly IReadOnlyList<ScriptedBlock> _microphoneBlocks;
        private int _deliveredCount;

        public ScriptedAudioCaptureBackend(
            IReadOnlyList<ScriptedBlock> systemBlocks,
            IReadOnlyList<ScriptedBlock> microphoneBlocks)
        {
            _systemBlocks = systemBlocks;
            _microphoneBlocks = microphoneBlocks;
        }

        public int DeliveredCount => Volatile.Read(ref _deliveredCount);

        public string Name => "Scripted recovery backend";
        public BackendAvailability Availability => new(true, null);

        public Task<IReadOnlyList<AudioAppInfo>> GetActiveAppsAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<AudioAppInfo>>(Array.Empty<AudioAppInfo>());

        public Task<IReadOnlyList<AudioDeviceInfo>> GetMicrophonesAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<AudioDeviceInfo>>(new[] { new AudioDeviceInfo("built-in", "Built-in Microphone", true) });

        public Task<IAudioSource> CreateSystemSourceAsync(AudioCaptureRequest request, CancellationToken cancellationToken = default) =>
            Task.FromResult<IAudioSource>(new ScriptedAudioSource(
                RecordingSourceKind.System, "Scripted system", _systemBlocks, _baseTicks, MarkDelivered));

        public Task<IAudioSource> CreateApplicationSourceAsync(string appId, AudioCaptureRequest request, CancellationToken cancellationToken = default) =>
            throw new CaptureUnavailableException("Application audio is not used in this test.");

        public Task<IAudioSource> CreateMicrophoneSourceAsync(string? deviceId, AudioCaptureRequest request, CancellationToken cancellationToken = default) =>
            Task.FromResult<IAudioSource>(new ScriptedAudioSource(
                RecordingSourceKind.Microphone, "Scripted microphone", _microphoneBlocks, _baseTicks, MarkDelivered));

        private void MarkDelivered() => Interlocked.Increment(ref _deliveredCount);
    }

    private sealed class ScriptedAudioSource : IAudioSource
    {
        private readonly IReadOnlyList<ScriptedBlock> _blocks;
        private readonly long _baseTicks;
        private readonly Action _onDelivered;
        private bool _running;

        public ScriptedAudioSource(
            RecordingSourceKind kind,
            string displayName,
            IReadOnlyList<ScriptedBlock> blocks,
            long baseTicks,
            Action onDelivered)
        {
            Kind = kind;
            DisplayName = displayName;
            _blocks = blocks;
            _baseTicks = baseTicks;
            _onDelivered = onDelivered;
        }

        public string Id => Kind.ToString();
        public string DisplayName { get; }
        public RecordingSourceKind Kind { get; }
        public AudioStreamFormat Format => new(48_000, 2);
        public bool IsRunning => _running;
        public event Action<SourceFault>? Faulted;

        public void Start(IAudioSink sink)
        {
            _running = true;
            foreach (ScriptedBlock block in _blocks)
            {
                foreach (SourceFault fault in block.Faults)
                    Faulted?.Invoke(fault);
                sink.Write(block.Samples, block.FirstFrame, _baseTicks + block.OffsetTicks, block.SampleRate, block.Channels);
            }
            _onDelivered();
        }

        public void Stop() => _running = false;

        public void Dispose() => Stop();
    }
}
