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

    private static double PulsePhaseDifferenceMs(int firstOnsetFrame, int secondOnsetFrame, int intervalMilliseconds = 300)
    {
        int intervalFrames = intervalMilliseconds * 48;
        int delta = ((firstOnsetFrame - secondOnsetFrame) % intervalFrames + intervalFrames) % intervalFrames;
        return Math.Min(delta, intervalFrames - delta) / 48.0;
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
            await WaitForSourcesDeliveredAsync(backend);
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
            // filled with silence, not remove time from the track. Source startup can add leading
            // silence, so compare the surviving pulses' phase and end position against the microphone.
            int systemFirst = FirstPulseOnsetFrame(system);
            int micFirst = FirstPulseOnsetFrame(mic);
            Assert.True(micFirst >= 450 * 48, $"First microphone pulse at {micFirst / 48.0:0.0} ms.");
            Assert.True(systemFirst >= 0, "The system track has no audio after the outage.");
            double phaseDifferenceMs = PulsePhaseDifferenceMs(systemFirst, micFirst);
            Assert.True(phaseDifferenceMs <= 50, $"System and microphone pulses differ by {phaseDifferenceMs:0.0} ms.");
            int systemLast = LastPulseOnsetFrame(system);
            int micLast = LastPulseOnsetFrame(mic);
            Assert.True(systemLast >= 0 && micLast >= 0, "Both tracks must still carry pulses at the end.");
            Assert.True(Math.Abs(systemLast - micLast) / 48.0 <= 50, "The system track must stay on the microphone's pulse grid to the end.");
            Assert.InRange(ToneAmplitudeAtPulse(system, 440, systemFirst), 0.25, 0.5);
            Assert.True(MaxAbsInWindow(system, micFirst - 7200, 4800) < 0.05, "No audio should arrive while the tap is being recreated.");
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
            await WaitForSourcesDeliveredAsync(backend);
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
            int micFirst = FirstPulseOnsetFrame(mic);
            int systemFirst = FirstPulseOnsetFrame(system);
            Assert.True(micFirst >= 450 * 48, $"First microphone pulse at {micFirst / 48.0:0.0} ms.");
            Assert.True(systemFirst >= 0, "The system track must carry audio after the disappearance.");
            double phaseDifferenceMs = PulsePhaseDifferenceMs(systemFirst, micFirst);
            Assert.True(phaseDifferenceMs <= 50, $"System and microphone pulses differ by {phaseDifferenceMs:0.0} ms.");
            int systemLast = LastPulseOnsetFrame(system);
            int micLast = LastPulseOnsetFrame(mic);
            Assert.True(systemLast >= 0 && micLast >= 0, "Both tracks must still carry pulses at the end.");
            Assert.True(Math.Abs(systemLast - micLast) / 48.0 <= 50, "The system track must stay on the microphone's pulse grid to the end.");
            // The microphone's first pulse is at capture 500 ms; the 250-650 ms gap must silence the
            // system track across it while the microphone keeps its pulse there and the system
            // returns on the next grid pulse at capture 800 ms.
            int captureZero = micFirst - 24_000;
            int systemPulseAt500 = captureZero + 24_000;
            Assert.True(MaxAbsInWindow(system, systemPulseAt500, 3360) < 0.05, "The system track must stay silent across the 0.5 s gap position.");
            Assert.InRange(ToneAmplitudeAtPulse(mic, 220, micFirst), 0.25, 0.5);
            Assert.InRange(ToneAmplitudeInPulseAfter(system, 440, (captureZero + 650 * 48) / 48_000.0), 0.25, 0.5);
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
            await WaitForSourcesDeliveredAsync(backend);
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
            int systemFirst = FirstPulseOnsetFrame(system);
            int micFirst = FirstPulseOnsetFrame(mic);
            Assert.True(micFirst >= 450 * 48, $"First microphone pulse at {micFirst / 48.0:0.0} ms.");
            Assert.True(systemFirst >= 0, "The system track has no audio after the rate change.");
            double phaseDifferenceMs = PulsePhaseDifferenceMs(systemFirst, micFirst);
            Assert.True(phaseDifferenceMs <= 50, $"System and microphone pulses differ by {phaseDifferenceMs:0.0} ms.");
            int systemLast = LastPulseOnsetFrame(system);
            int micLast = LastPulseOnsetFrame(mic);
            Assert.True(systemLast >= 0 && micLast >= 0, "Both tracks must still carry pulses at the end.");
            Assert.True(Math.Abs(systemLast - micLast) / 48.0 <= 50, "The system track must stay on the microphone's pulse grid to the end.");
            // After the rate change the tone is still 440 Hz at 48 kHz and pulses line up with the microphone track.
            int captureZero = micFirst - 24_000;
            int pulseAfterRateChange = captureZero + 38_400;
            Assert.InRange(ToneAmplitudeInPulseAfter(system, 440, pulseAfterRateChange / 48_000.0 - 0.001), 0.25, 0.5);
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
            await WaitForSourcesDeliveredAsync(backend);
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
            int systemFirst = FirstPulseOnsetFrame(system);
            int micFirst = FirstPulseOnsetFrame(mic);
            Assert.True(systemFirst >= 0, "The system track has no audio.");
            Assert.True(micFirst >= 0, "The microphone track has no audio after the fallback gap.");
            double phaseDifferenceMs = PulsePhaseDifferenceMs(systemFirst, micFirst);
            Assert.True(phaseDifferenceMs <= 50, $"System and microphone pulses differ by {phaseDifferenceMs:0.0} ms.");
            int systemLast = LastPulseOnsetFrame(system);
            int micLast = LastPulseOnsetFrame(mic);
            Assert.True(systemLast >= 0 && micLast >= 0, "Both tracks must still carry pulses at the end.");
            Assert.True(Math.Abs(systemLast - micLast) / 48.0 <= 50, "The microphone track must stay on the system track's pulse grid to the end.");
            // The microphone continues the same track with its tone after the fallback gap.
            int captureZero = systemFirst - 24_000;
            Assert.InRange(ToneAmplitudeInPulseAfter(mic, 220, (captureZero + 450 * 48) / 48_000.0), 0.25, 0.5);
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
}
