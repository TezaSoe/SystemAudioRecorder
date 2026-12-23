using System.Diagnostics;
using SystemAudioRecording.Core.Audio;
using SystemAudioRecording.Core.Conversion;
using SystemAudioRecording.Core.Models;
using SystemAudioRecording.Core.Recording;
using Xunit;

namespace SystemAudioRecording.Core.Tests;

public class OutageAlignmentTests
{
    private const int BlockFrames = 480;
    private const int BlockMs = 10;

    [Fact]
    public async Task Microphone_fallback_with_150ms_capture_latency_keeps_the_original_time_base()
    {
        using var folder = new TempFolder();
        var blocks = new List<ScriptedBlock>();
        double firstCaptureMs = 0;
        double pulseCaptureMs = 0;
        for (int elapsedMs = 0; elapsedMs < 1300; elapsedMs += BlockMs)
        {
            double captureMs;
            if (elapsedMs < 400)
            {
                captureMs = elapsedMs;
            }
            else if (elapsedMs < 700)
            {
                captureMs = elapsedMs + 10;
            }
            else
            {
                captureMs = elapsedMs - 150;
            }

            if (elapsedMs == 0)
                firstCaptureMs = captureMs;
            bool pulse = elapsedMs == 0 || elapsedMs == 900;
            if (elapsedMs == 900)
                pulseCaptureMs = captureMs;
            blocks.Add(new ScriptedBlock(pulse ? CreatePulse() : new float[BlockFrames * 2], MsToTicks(captureMs)));
        }

        double expectedMs = pulseCaptureMs - firstCaptureMs;
        double pulseMs = await RecordAndLocatePulseAsync(folder, blocks);

        // The pulse was captured 200 ms after the fallback started (at elapsed 900 ms) with
        // 150 ms capture latency: its capture time on the original time base is 750 ms. A rebase
        // on the backwards timestamp would place it 150 ms later (900 ms) instead.
        Assert.Equal(750.0, expectedMs, 3);
        Assert.InRange(pulseMs, expectedMs - 50, expectedMs + 50);
    }

    [Fact]
    public async Task Clock_restart_rebases_the_track_at_the_new_time_base()
    {
        using var folder = new TempFolder();
        var blocks = new List<ScriptedBlock>();
        long firstOffsetTicks = 0;
        long lastPreRestartOffsetTicks = 0;
        long restartOffsetTicks = 0;
        long pulseOffsetTicks = 0;
        for (int elapsedMs = 0; elapsedMs < 700; elapsedMs += BlockMs)
        {
            double captureMs;
            if (elapsedMs < 400)
            {
                captureMs = elapsedMs;
                lastPreRestartOffsetTicks = MsToTicks(captureMs);
            }
            else
            {
                captureMs = -5000 + (elapsedMs - 400);
                if (elapsedMs == 400)
                    restartOffsetTicks = MsToTicks(captureMs);
            }

            if (elapsedMs == 0)
                firstOffsetTicks = MsToTicks(captureMs);
            bool pulse = elapsedMs == 0 || elapsedMs == 600;
            if (elapsedMs == 600)
                pulseOffsetTicks = MsToTicks(captureMs);
            blocks.Add(new ScriptedBlock(pulse ? CreatePulse() : new float[BlockFrames * 2], MsToTicks(captureMs)));
        }

        double beforeRestartMs = (lastPreRestartOffsetTicks + MsToTicks(BlockMs) - firstOffsetTicks) * 1000.0 / Stopwatch.Frequency;
        double expectedMs = beforeRestartMs + (pulseOffsetTicks - restartOffsetTicks) * 1000.0 / Stopwatch.Frequency;
        double pulseMs = await RecordAndLocatePulseAsync(folder, blocks);

        // A capture clock that restarts 5 s in the past is a real restart, not device latency:
        // the track must rebase at the restart block instead of trimming the new audio away.
        Assert.Equal(600.0, expectedMs, 3);
        Assert.InRange(pulseMs, expectedMs - 50, expectedMs + 50);
    }

    private static async Task<double> RecordAndLocatePulseAsync(TempFolder folder, IReadOnlyList<ScriptedBlock> blocks)
    {
        var backend = new ScriptedMicrophoneBackend(blocks);
        var engine = new RecordingEngine(backend, new AudioConversionService());
        try
        {
            var request = new RecordingRequest(
                folder.Path,
                OutputMode.Separate,
                RecordingFormat.Wav,
                AppConstants.DefaultMp3BitrateKbps,
                AppConstants.DefaultOpusBitrateKbps,
                new[] { new RecordingSourceRequest(RecordingSourceKind.Microphone) });
            await engine.StartAsync(request);
            await backend.Delivered.Task.WaitAsync(TimeSpan.FromSeconds(10));
            RecordingResult result = await engine.StopAsync();
            Assert.True(result.Succeeded, result.Message);

            string micPath = Assert.Single(result.OutputPaths);
            using var reader = new WavReader(micPath);
            float[] samples = reader.ReadAllForTests();
            var pulseOnsetFrames = new List<int>();
            int quietGapFrames = AppConstants.SampleRate / 200;
            int lastLoudFrame = -1;
            for (int frame = 0; frame < samples.Length / 2; frame++)
            {
                if (Math.Abs(samples[frame * 2]) > 0.05f)
                {
                    if (lastLoudFrame < 0 || frame - lastLoudFrame > quietGapFrames)
                        pulseOnsetFrames.Add(frame);
                    lastLoudFrame = frame;
                }
            }
            Assert.True(pulseOnsetFrames.Count >= 2,
                $"Expected a reference pulse and a tested pulse, found {pulseOnsetFrames.Count} pulse onset(s).");
            int referenceFrame = pulseOnsetFrames[0];
            int testedFrame = pulseOnsetFrames[1];
            return (testedFrame - referenceFrame) * 1000.0 / AppConstants.SampleRate;
        }
        finally
        {
            await engine.DisposeAsync();
        }
    }

    private static long MsToTicks(double milliseconds) =>
        (long)Math.Round(milliseconds * Stopwatch.Frequency / 1000.0);

    private static float[] CreatePulse()
    {
        float[] samples = new float[BlockFrames * 2];
        for (int i = 0; i < BlockFrames; i++)
        {
            float sample = (float)(Math.Sin(2 * Math.PI * 1000 * i / 48000.0) * 0.5);
            samples[i * 2] = sample;
            samples[i * 2 + 1] = sample;
        }
        return samples;
    }

    private readonly record struct ScriptedBlock(float[] Samples, long OffsetTicks);

    private sealed class ScriptedMicrophoneBackend : IAudioCaptureBackend
    {
        private readonly IReadOnlyList<ScriptedBlock> _blocks;

        public ScriptedMicrophoneBackend(IReadOnlyList<ScriptedBlock> blocks)
        {
            _blocks = blocks;
        }

        public TaskCompletionSource Delivered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public string Name => "Scripted fake backend";
        public BackendAvailability Availability => new(true, null);
        public Task<IReadOnlyList<AudioAppInfo>> GetActiveAppsAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<AudioAppInfo>>(Array.Empty<AudioAppInfo>());
        public Task<IReadOnlyList<AudioDeviceInfo>> GetMicrophonesAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<AudioDeviceInfo>>(new[] { new AudioDeviceInfo("fallback", "Fallback", true) });
        public Task<IAudioSource> CreateSystemSourceAsync(AudioCaptureRequest request, CancellationToken cancellationToken = default) =>
            throw new CaptureUnavailableException("System audio is not used in this test.");
        public Task<IAudioSource> CreateApplicationSourceAsync(string appId, AudioCaptureRequest request, CancellationToken cancellationToken = default) =>
            throw new CaptureUnavailableException("Application audio is not used in this test.");
        public Task<IAudioSource> CreateMicrophoneSourceAsync(string? deviceId, AudioCaptureRequest request, CancellationToken cancellationToken = default) =>
            Task.FromResult<IAudioSource>(new ScriptedMicrophoneSource(_blocks, Delivered));

        private sealed class ScriptedMicrophoneSource : IAudioSource
        {
            private readonly IReadOnlyList<ScriptedBlock> _blocks;
            private readonly TaskCompletionSource _delivered;
            private bool _running;

            public ScriptedMicrophoneSource(IReadOnlyList<ScriptedBlock> blocks, TaskCompletionSource delivered)
            {
                _blocks = blocks;
                _delivered = delivered;
            }

            public string Id => "microphone";
            public string DisplayName => "Scripted microphone";
            public RecordingSourceKind Kind => RecordingSourceKind.Microphone;
            public AudioStreamFormat Format => new(48000, 2);
            public bool IsRunning => _running;
            public event Action<SourceFault>? Faulted { add { } remove { } }

            public void Start(IAudioSink sink)
            {
                _running = true;
                long baseTicks = Stopwatch.GetTimestamp();
                foreach (ScriptedBlock block in _blocks)
                    sink.Write(block.Samples, 0, baseTicks + block.OffsetTicks, 48000, 2);
                _delivered.TrySetResult();
            }

            public void Stop() => _running = false;

            public void Dispose() => Stop();
        }
    }
}
