using System.Diagnostics;
using TezaSoe.SystemAudioRecording.Core.Audio;
using TezaSoe.SystemAudioRecording.Core.Conversion;
using TezaSoe.SystemAudioRecording.Core.Models;
using TezaSoe.SystemAudioRecording.Core.Recording;
using Xunit;

namespace TezaSoe.SystemAudioRecording.Core.Tests;

[Collection("EngineThreadPool")]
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

    [Theory]
    [InlineData(35)]
    [InlineData(600)]
    public async Task Long_system_outage_is_filled_with_silence_and_both_tracks_keep_the_pulse_position(int outageSeconds)
    {
        using var folder = new TempFolder();
        const int blockMs = 500;
        const int blockFrames = blockMs * 48;
        int pulseMs = (outageSeconds + 2) * 1000;
        int finalStartMs = pulseMs + blockMs;
        int totalMs = finalStartMs + blockMs;
        var firstBlocksProcessed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var backend = new OutageDualBackend(outageSeconds * 1000, pulseMs, finalStartMs, totalMs, blockMs, blockFrames, firstBlocksProcessed.Task);
        var engine = new RecordingEngine(backend, new AudioConversionService());
        engine.StatusUpdated += status =>
        {
            if (status.Tracks.Count == 2 && status.Tracks.All(t => t.Level.Peak > 0.01f))
                firstBlocksProcessed.TrySetResult();
        };
        try
        {
            var request = new RecordingRequest(
                folder.Path,
                OutputMode.Separate,
                RecordingFormat.Wav,
                AppConstants.DefaultMp3BitrateKbps,
                AppConstants.DefaultOpusBitrateKbps,
                new[]
                {
                    new RecordingSourceRequest(RecordingSourceKind.System),
                    new RecordingSourceRequest(RecordingSourceKind.Microphone)
                });
            await engine.StartAsync(request);
            await backend.Delivered.Task.WaitAsync(TimeSpan.FromSeconds(60));
            RecordingResult result = await engine.StopAsync();
            Assert.True(result.Succeeded, result.Message);
            Assert.Equal(2, result.OutputPaths.Count);
            string systemPath = Assert.Single(result.OutputPaths, p => p.Contains("_system"));
            string micPath = Assert.Single(result.OutputPaths, p => p.Contains("_microphone"));

            double expectedMs = pulseMs;
            long systemFrames;
            double systemPulseMs;
            long systemFramesAfterReference;
            using (var reader = new WavReader(systemPath))
            {
                systemFrames = reader.FrameCount;
                (systemPulseMs, systemFramesAfterReference) = LocatePulseRelativeToReference(reader.ReadAllForTests(), systemFrames, "System");
            }
            long micFrames;
            double micPulseMs;
            long micFramesAfterReference;
            using (var reader = new WavReader(micPath))
            {
                micFrames = reader.FrameCount;
                (micPulseMs, micFramesAfterReference) = LocatePulseRelativeToReference(reader.ReadAllForTests(), micFrames, "Microphone");
            }

            Assert.True(systemPulseMs >= expectedMs - 50 && systemPulseMs <= expectedMs + 50,
                $"System pulse at {systemPulseMs:0.00} ms after the reference tone (expected {expectedMs:0.00} ms, {systemFrames} frames, mic {micFrames} frames, expected frames {totalMs * 48}).");
            Assert.True(micPulseMs >= expectedMs - 50 && micPulseMs <= expectedMs + 50,
                $"Microphone pulse at {micPulseMs:0.00} ms after the reference tone (expected {expectedMs:0.00} ms, {micFrames} frames, system {systemFrames} frames).");
            Assert.True(Math.Abs(systemFramesAfterReference - micFramesAfterReference) / 48.0 < 50,
                $"Track lengths counted from the reference tone differ by {Math.Abs(systemFramesAfterReference - micFramesAfterReference) / 48.0:0.0} ms (system {systemFramesAfterReference}, microphone {micFramesAfterReference} frames after reference; totals {systemFrames}, {micFrames}).");
        }
        finally
        {
            await engine.DisposeAsync();
        }
    }

    private static (double PulseMs, long FramesAfterReference) LocatePulseRelativeToReference(float[] samples, long frameCount, string trackName)
    {
        var onsets = new List<int>();
        int quietGapFrames = AppConstants.SampleRate / 200;
        int lastLoudFrame = -1;
        for (int frame = 0; frame < samples.Length / 2; frame++)
        {
            if (Math.Abs(samples[frame * 2]) > 0.05f)
            {
                if (lastLoudFrame < 0 || frame - lastLoudFrame > quietGapFrames)
                    onsets.Add(frame);
                lastLoudFrame = frame;
            }
        }
        Assert.True(onsets.Count >= 2,
            $"{trackName}: expected a reference tone and a tested pulse, found {onsets.Count} pulse onset(s).");
        int referenceFrame = onsets[0];
        int testedFrame = onsets[1];
        return ((testedFrame - referenceFrame) * 1000.0 / AppConstants.SampleRate, frameCount - referenceFrame);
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

    private sealed class OutageDualBackend : IAudioCaptureBackend
    {
        private readonly int _outageMs;
        private readonly int _pulseMs;
        private readonly int _finalStartMs;
        private readonly int _totalMs;
        private readonly int _blockMs;
        private readonly int _blockFrames;
        private readonly long _baseTicks;
        private readonly float[] _silence;
        private readonly float[] _firstBlock;
        private readonly float[] _pulse;
        private readonly Task _firstBlocksProcessed;
        private int _completed;

        public OutageDualBackend(int outageMs, int pulseMs, int finalStartMs, int totalMs, int blockMs, int blockFrames, Task firstBlocksProcessed)
        {
            _firstBlocksProcessed = firstBlocksProcessed;
            _outageMs = outageMs;
            _pulseMs = pulseMs;
            _finalStartMs = finalStartMs;
            _totalMs = totalMs;
            _blockMs = blockMs;
            _blockFrames = blockFrames;
            // Start the scripted clock 60 s ahead of the engine anchor, so the first block of each
            // track rebases the time base and frame 0 is exactly the first scripted timestamp.
            _baseTicks = Stopwatch.GetTimestamp() + MsToTicks(60_000);
            _silence = new float[blockFrames * 2];
            _firstBlock = new float[blockFrames * 2];
            int referenceFrames = AppConstants.SampleRate / 10;
            for (int i = 0; i < referenceFrames; i++)
            {
                float sample = (float)(Math.Sin(2 * Math.PI * 1000 * i / 48000.0) * 0.5);
                _firstBlock[i * 2] = sample;
                _firstBlock[i * 2 + 1] = sample;
            }
            _pulse = new float[blockFrames * 2];
            for (int i = 0; i < blockFrames; i++)
            {
                float sample = (float)(Math.Sin(2 * Math.PI * 1000 * i / 48000.0) * 0.5);
                _pulse[i * 2] = sample;
                _pulse[i * 2 + 1] = sample;
            }
        }

        public TaskCompletionSource Delivered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public string Name => "Outage scripted fake backend";
        public BackendAvailability Availability => new(true, null);
        public Task<IReadOnlyList<AudioAppInfo>> GetActiveAppsAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<AudioAppInfo>>(Array.Empty<AudioAppInfo>());
        public Task<IReadOnlyList<AudioDeviceInfo>> GetMicrophonesAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<AudioDeviceInfo>>(new[] { new AudioDeviceInfo("default", "Default", true) });
        public Task<IAudioSource> CreateSystemSourceAsync(AudioCaptureRequest request, CancellationToken cancellationToken = default) =>
            Task.FromResult<IAudioSource>(CreateSource(RecordingSourceKind.System, isSystem: true));
        public Task<IAudioSource> CreateApplicationSourceAsync(string appId, AudioCaptureRequest request, CancellationToken cancellationToken = default) =>
            throw new CaptureUnavailableException("Application audio is not used in this test.");
        public Task<IAudioSource> CreateMicrophoneSourceAsync(string? deviceId, AudioCaptureRequest request, CancellationToken cancellationToken = default) =>
            Task.FromResult<IAudioSource>(CreateSource(RecordingSourceKind.Microphone, isSystem: false));

        private void NotifyCompleted()
        {
            if (Interlocked.Increment(ref _completed) == 2)
                Delivered.TrySetResult();
        }

        private OutageSource CreateSource(RecordingSourceKind kind, bool isSystem) =>
            new(kind, isSystem, _outageMs, _pulseMs, _finalStartMs, _totalMs, _blockMs, _blockFrames, _baseTicks, _silence, _firstBlock, _pulse, _firstBlocksProcessed, NotifyCompleted);

        private sealed class OutageSource : IAudioSource
        {
            private readonly RecordingSourceKind _kind;
            private readonly bool _isSystem;
            private readonly int _outageMs;
            private readonly int _pulseMs;
            private readonly int _finalStartMs;
            private readonly int _totalMs;
            private readonly int _blockMs;
            private readonly int _blockFrames;
            private readonly long _baseTicks;
            private readonly float[] _silence;
            private readonly float[] _firstBlock;
            private readonly float[] _pulse;
            private readonly Task _firstBlocksProcessed;
            private readonly Action _notifyCompleted;
            private readonly ManualResetEventSlim _stop = new(false);
            private Thread? _thread;
            private bool _running;

            public OutageSource(RecordingSourceKind kind, bool isSystem, int outageMs, int pulseMs, int finalStartMs, int totalMs,
                int blockMs, int blockFrames, long baseTicks, float[] silence, float[] firstBlock, float[] pulse, Task firstBlocksProcessed, Action notifyCompleted)
            {
                _kind = kind;
                _isSystem = isSystem;
                _outageMs = outageMs;
                _pulseMs = pulseMs;
                _finalStartMs = finalStartMs;
                _totalMs = totalMs;
                _blockMs = blockMs;
                _blockFrames = blockFrames;
                _baseTicks = baseTicks;
                _silence = silence;
                _firstBlock = firstBlock;
                _pulse = pulse;
                _firstBlocksProcessed = firstBlocksProcessed;
                _notifyCompleted = notifyCompleted;
            }

            public string Id => _kind.ToString();
            public string DisplayName => $"Scripted {_kind}";
            public RecordingSourceKind Kind => _kind;
            public AudioStreamFormat Format => new(48000, 2);
            public bool IsRunning => _running;
            public event Action<SourceFault>? Faulted { add { } remove { } }

            public void Start(IAudioSink sink)
            {
                _running = true;
                long baseTicks = _baseTicks;
                // Deliver the first block before Start returns so the engine does not start its
                // idle-clock padding before the scripted timeline begins.
                while (!_stop.IsSet)
                {
                    if (sink.Write(_firstBlock, 0, baseTicks, 48000, 2))
                        break;
                    Thread.Sleep(1);
                }
                _thread = new Thread(() => WriteBlocks(sink, baseTicks)) { IsBackground = true, Name = $"scripted-{_kind}" };
                _thread.Start();
            }

            private void WriteBlocks(IAudioSink sink, long baseTicks)
            {
                void WriteAt(int ms, float[] samples)
                {
                    long timestamp = baseTicks + MsToTicks(ms);
                    while (!_stop.IsSet)
                    {
                        if (sink.Write(samples, 0, timestamp, 48000, 2))
                            return;
                        Thread.Sleep(1);
                    }
                }

                if (_isSystem)
                {
                    WriteAt(_outageMs, _silence);
                    WriteAt(_pulseMs, _pulse);
                    WriteAt(_finalStartMs, _silence);
                }
                else
                {
                    _firstBlocksProcessed.Wait(TimeSpan.FromSeconds(10));
                    for (int ms = _blockMs; ms < _totalMs; ms += _blockMs)
                    {
                        if (_stop.IsSet)
                            break;
                        WriteAt(ms, ms == _pulseMs ? _pulse : _silence);
                    }
                }

                _notifyCompleted();
            }

            public void Stop()
            {
                _running = false;
                _stop.Set();
                _thread?.Join(TimeSpan.FromSeconds(10));
            }

            public void Dispose() => Stop();
        }
    }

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
