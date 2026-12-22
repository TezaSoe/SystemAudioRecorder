using System.Diagnostics;
using SystemAudioRecording.Core.Audio;
using SystemAudioRecording.Core.Conversion;
using SystemAudioRecording.Core.Models;
using SystemAudioRecording.Core.Recording;
using Xunit;

namespace SystemAudioRecording.Core.Tests;

public class RecoveryEngineTests
{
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

    private static int FirstPulseOnsetFrame(float[] stereo, double threshold = 0.08)
    {
        int frames = stereo.Length / 2;
        for (int i = 0; i < frames; i++)
        {
            if (Math.Abs(stereo[i * 2]) > threshold)
                return i;
        }
        return -1;
    }

    private static double ToneAmplitudeInPulseAfter(float[] stereo, double frequency, double afterSeconds, double threshold = 0.15)
    {
        int start = (int)(afterSeconds * 48_000);
        int frames = stereo.Length / 2;
        int onset = -1;
        for (int i = start; i < frames; i++)
        {
            if (Math.Abs(stereo[i * 2]) > threshold)
            {
                onset = i;
                break;
            }
        }
        if (onset < 0)
            return 0;
        int length = Math.Min((int)(0.04 * 48_000), frames - onset) * 2;
        return TestAudio.AmplitudeAt(stereo.AsSpan(onset * 2, length), frequency);
    }

    private static int LastPulseOnsetFrame(float[] stereo, double threshold = 0.08)
    {
        int frames = stereo.Length / 2;
        for (int i = frames - 1; i >= 0; i--)
        {
            if (Math.Abs(stereo[i * 2]) > threshold)
            {
                // Walk back to the start of this contiguous pulse.
                while (i > 0 && Math.Abs(stereo[(i - 1) * 2]) > 0.005)
                    i--;
                return i;
            }
        }
        return -1;
    }

    [Fact]
    public async Task TapRecreateFailures_RecordingSurvives_FilesFullLength_AndAlignedAfterRecovery()
    {
        using var folder = new TempFolder();
        var backend = new FakeAudioCaptureBackend(PulseOptions());
        var engine = new RecordingEngine(backend, new AudioConversionService());
        try
        {
            await engine.StartAsync(Request(folder.Path,
                new RecordingSourceRequest(RecordingSourceKind.System),
                new RecordingSourceRequest(RecordingSourceKind.Microphone)));
            await WaitUntilAsync(() => backend.CreatedSources.Count == 2 && backend.CreatedSources.All(s => s.IsRunning));
            FakeAudioSource systemSource = backend.CreatedSources.Single(s => s.Kind == RecordingSourceKind.System);
            await Task.Delay(350);
            systemSource.SimulateRecreateFailures(4, 25);
            await Task.Delay(900);
            RecordingResult result = await engine.StopAsync();

            Assert.True(result.Succeeded, result.Message);
            string systemPath = Assert.Single(result.OutputPaths, p => p.Contains("_system"));
            string micPath = Assert.Single(result.OutputPaths, p => p.Contains("_microphone"));
            using var systemReader = new WavReader(systemPath);
            using var micReader = new WavReader(micPath);
            double lengthDifferenceMs = Math.Abs(systemReader.FrameCount - micReader.FrameCount) / 48.0;
            Assert.True(lengthDifferenceMs < 50, $"Tracks differ by {lengthDifferenceMs:0.0} ms.");
            Assert.InRange(systemReader.Duration.TotalSeconds, 0.9, 1.8);
            Assert.InRange(micReader.Duration.TotalSeconds, 0.9, 1.8);

            float[] system = systemReader.ReadAllForTests();
            float[] mic = micReader.ReadAllForTests();
            // The first pulse is scheduled 500 ms into capture on both tracks; the outage must be
            // filled with silence, not remove time from the track.
            int systemFirst = FirstPulseOnsetFrame(system);
            int micFirst = FirstPulseOnsetFrame(mic);
            Assert.InRange(systemFirst / 48.0, 450, 550);
            Assert.InRange(Math.Abs(systemFirst - micFirst) / 48.0, 0, 50);
            // Tone is present again after the outage (around 0.8 s) at the microphone's clock position.
            Assert.InRange(ToneAmplitudeInPulseAfter(system, 440, 0.72), 0.25, 0.5);
            float[] gap = system.AsSpan((int)(0.36 * 48_000) * 2, (int)(0.12 * 48_000) * 2).ToArray();
            Assert.True(TestAudio.MaxAbs(gap) < 0.05, "No audio should arrive while the tap is being recreated.");
        }
        finally
        {
            await engine.DisposeAsync();
        }
    }

    [Fact]
    public async Task SourceDisappearAndReturn_RecordingSurvives_AndFillsSilenceAtRightPosition()
    {
        using var folder = new TempFolder();
        var backend = new FakeAudioCaptureBackend(PulseOptions());
        var engine = new RecordingEngine(backend, new AudioConversionService());
        try
        {
            await engine.StartAsync(Request(folder.Path,
                new RecordingSourceRequest(RecordingSourceKind.System),
                new RecordingSourceRequest(RecordingSourceKind.Microphone)));
            await WaitUntilAsync(() => backend.CreatedSources.Count == 2 && backend.CreatedSources.All(s => s.IsRunning));
            FakeAudioSource systemSource = backend.CreatedSources.Single(s => s.Kind == RecordingSourceKind.System);
            await Task.Delay(250);
            systemSource.SimulateDisappear(400);
            await Task.Delay(900);
            RecordingResult result = await engine.StopAsync();

            Assert.True(result.Succeeded, result.Message);
            string systemPath = Assert.Single(result.OutputPaths, p => p.Contains("_system"));
            string micPath = Assert.Single(result.OutputPaths, p => p.Contains("_microphone"));
            using var systemReader = new WavReader(systemPath);
            using var micReader = new WavReader(micPath);
            Assert.True(Math.Abs(systemReader.FrameCount - micReader.FrameCount) / 48.0 < 50, $"Both files must have the full length: system={systemReader.FrameCount / 48.0:0.0} ms, mic={micReader.FrameCount / 48.0:0.0} ms.");
            float[] system = systemReader.ReadAllForTests();
            float[] mic = micReader.ReadAllForTests();
            // The pulse scheduled at 1.1 s must land within 50 ms of that position on both tracks.
            int frame1100 = (int)(1.1 * 48_000);
            foreach (float[] track in new[] { system, mic })
            {
                int pulseIndex = -1;
                for (int i = frame1100 - 2400; i < frame1100 + 2400; i++)
                {
                    if (Math.Abs(track[i * 2]) > 0.08)
                    {
                        pulseIndex = i;
                        break;
                    }
                }
                Assert.True(pulseIndex >= 0, "Audio after the disappearance must be aligned to the recording clock within 50 ms.");
                Assert.InRange(pulseIndex - frame1100, -2400, 2400);
            }
            // The gap at 0.3-0.7 s is silence on the system track while the microphone keeps its pulse at 0.5 s.
            int frame500 = (int)(0.5 * 48_000);
            Assert.True(Math.Abs(mic[frame500 * 2]) > 0.05 || Math.Abs(mic[(frame500 + 48) * 2]) > 0.05);
            Assert.InRange(Math.Abs(system[frame500 * 2]), 0f, 0.05f);
        }
        finally
        {
            await engine.DisposeAsync();
        }
    }

    [Fact]
    public async Task SampleRateChangeMidRecording_ResetsResamplerAndDrift_AndStaysAligned()
    {
        using var folder = new TempFolder();
        var backend = new FakeAudioCaptureBackend(PulseOptions());
        var engine = new RecordingEngine(backend, new AudioConversionService());
        try
        {
            await engine.StartAsync(Request(folder.Path,
                new RecordingSourceRequest(RecordingSourceKind.System),
                new RecordingSourceRequest(RecordingSourceKind.Microphone)));
            await WaitUntilAsync(() => backend.CreatedSources.Count == 2 && backend.CreatedSources.All(s => s.IsRunning));
            FakeAudioSource systemSource = backend.CreatedSources.Single(s => s.Kind == RecordingSourceKind.System);
            await Task.Delay(300);
            systemSource.SwitchSampleRate(44_100);
            await Task.Delay(900);
            RecordingResult result = await engine.StopAsync();

            Assert.True(result.Succeeded, result.Message);
            string systemPath = Assert.Single(result.OutputPaths, p => p.Contains("_system"));
            string micPath = Assert.Single(result.OutputPaths, p => p.Contains("_microphone"));
            using var systemReader = new WavReader(systemPath);
            using var micReader = new WavReader(micPath);
            Assert.True(Math.Abs(systemReader.FrameCount - micReader.FrameCount) / 48.0 < 50, $"Both files must have the full length: system={systemReader.FrameCount / 48.0:0.0} ms, mic={micReader.FrameCount / 48.0:0.0} ms.");
            float[] system = systemReader.ReadAllForTests();
            float[] mic = micReader.ReadAllForTests();
            // After the rate change the tone is still 440 Hz at 48 kHz and pulses line up with the microphone track.
            Assert.InRange(ToneAmplitudeInPulseAfter(system, 440, 0.7), 0.25, 0.5);
            int systemFirst = FirstPulseOnsetFrame(system);
            int micFirst = FirstPulseOnsetFrame(mic);
            Assert.InRange(Math.Abs(systemFirst - micFirst) / 48.0, 0, 50);
        }
        finally
        {
            await engine.DisposeAsync();
        }
    }

    [Fact]
    public async Task MicrophoneFallback_ContinuesSameTrack_ReportsNewMicrophoneOnce_AndStaysAligned()
    {
        using var folder = new TempFolder();
        var backend = new FakeAudioCaptureBackend(PulseOptions());
        var engine = new RecordingEngine(backend, new AudioConversionService());
        var messages = new List<RecordingMessage>();
        engine.Message += messages.Add;
        try
        {
            await engine.StartAsync(Request(folder.Path,
                new RecordingSourceRequest(RecordingSourceKind.System),
                new RecordingSourceRequest(RecordingSourceKind.Microphone)));
            await WaitUntilAsync(() => backend.CreatedSources.Count == 2 && backend.CreatedSources.All(s => s.IsRunning));
            FakeAudioSource micSource = backend.CreatedSources.Single(s => s.Kind == RecordingSourceKind.Microphone);
            await Task.Delay(250);
            micSource.SimulateMicrophoneFallback("Built-in Microphone", 200);
            micSource.SwitchSampleRate(44_100);
            micSource.SwitchChannels(1);
            await Task.Delay(800);
            RecordingResult result = await engine.StopAsync();

            Assert.True(result.Succeeded, result.Message);
            int fallbackMessages = messages.Count(m => m.Text.Contains("Built-in Microphone", StringComparison.Ordinal));
            Assert.Equal(1, fallbackMessages);
            string systemPath = Assert.Single(result.OutputPaths, p => p.Contains("_system"));
            string micPath = Assert.Single(result.OutputPaths, p => p.Contains("_microphone"));
            using var systemReader = new WavReader(systemPath);
            using var micReader = new WavReader(micPath);
            Assert.True(Math.Abs(systemReader.FrameCount - micReader.FrameCount) / 48.0 < 50, $"Both files must have the full length: system={systemReader.FrameCount / 48.0:0.0} ms, mic={micReader.FrameCount / 48.0:0.0} ms.");
            float[] mic = micReader.ReadAllForTests();
            float[] system = systemReader.ReadAllForTests();
            // The microphone continues the same track with its tone after the fallback.
            Assert.InRange(ToneAmplitudeInPulseAfter(mic, 220, 0.7), 0.25, 0.5);
            int systemFirst = FirstPulseOnsetFrame(system);
            int micFirst = FirstPulseOnsetFrame(mic);
            Assert.InRange(Math.Abs(systemFirst - micFirst) / 48.0, 0, 50);
        }
        finally
        {
            await engine.DisposeAsync();
        }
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
            await WaitUntilAsync(() => backend.CreatedSources.Count == 2 && backend.CreatedSources.All(s => s.IsRunning));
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
}
