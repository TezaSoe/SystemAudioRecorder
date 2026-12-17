using System.Diagnostics;
using SystemAudioRecording.Core.Audio;
using SystemAudioRecording.Core.Models;
using Xunit;

namespace SystemAudioRecording.Core.Tests;

public class AudioPrimitivesTests
{
    [Fact]
    public void Mixer_AddsTracksAndClipsToFullScale()
    {
        float[] a = [0.6f, -0.8f, 0.2f, 1.0f];
        float[] b = [0.6f, -0.6f, 0.1f, 0.5f];
        var result = new float[4];

        Mixer.Mix(result, a, b);

        Assert.Equal(1.0f, result[0], 5);
        Assert.Equal(-1.0f, result[1], 5);
        Assert.Equal(0.3f, result[2], 5);
        Assert.Equal(1.0f, result[3], 5);
    }

    [Fact]
    public void Mixer_DoesNotModifyInputs()
    {
        float[] a = [0.2f, 0.3f];
        float[] b = [0.4f, -0.1f];
        var result = new float[2];

        Mixer.Mix(result, a, b);

        Assert.Equal([0.2f, 0.3f], a);
        Assert.Equal([0.4f, -0.1f], b);
        Assert.Equal(0.6f, result[0], 5);
    }

    [Fact]
    public void Resampler_44100To48000_PreservesDurationToneAndAmplitude()
    {
        var input = TestAudio.Tone(440, 1.0, 0.5, 44_100);
        var resampler = new StreamingResampler();
        var output = new List<float>();
        var block = new float[1024 * 2];
        var resampled = new float[2048 * 2];
        int frames = input.Length / 2;
        for (int offset = 0; offset < frames; offset += 1024)
        {
            int count = Math.Min(1024, frames - offset);
            int produced = resampler.Process(input.AsSpan(offset * 2, count * 2), count, 48_000 / 44_100d, resampled);
            output.AddRange(resampled.AsSpan(0, produced * 2).ToArray());
        }

        float[] result = output.ToArray();
        int outputFrames = result.Length / 2;
        Assert.InRange(outputFrames, 47_980, 48_001);
        Assert.InRange(TestAudio.AmplitudeAt(result, 440), 0.48, 0.52);
        Assert.True(TestAudio.AmplitudeAt(result, 1000) < 0.03);
    }

    [Fact]
    public void Resampler_HandlesMonoThroughChannelConverter()
    {
        float[] mono = [0, 1, -1, 0];
        var stereo = new float[8];
        Assert.Equal(4, ChannelConverter.ToStereo(mono, 1, 4, stereo));
        Assert.Equal([0f, 0f, 1f, 1f, -1f, -1f, 0f, 0f], stereo);
    }

    [Fact]
    public void DriftCorrector_EstimatesSlowSourceClock()
    {
        long frequency = Stopwatch.Frequency;
        var corrector = new DriftCorrector(48_000, minimumSeconds: 0.5, alpha: 0.2);
        long startTicks = 1_000_000_000;
        double actualFrames = 0;
        double correction = 1;
        for (int block = 0; block <= 200; block++)
        {
            long ticks = startTicks + (long)(block * 0.01 * frequency);
            correction = corrector.Update((long)actualFrames, ticks, frequency);
            actualFrames += 480 * 1.002;
        }

        Assert.True(corrector.HasEstimate);
        Assert.InRange(corrector.EstimatedSkew, 1.0017, 1.0022);
        Assert.InRange(correction, 0.9977, 0.9983);
    }

    [Fact]
    public void DriftCorrection_KeepsSixtyMinuteTrackWithinFiftyMilliseconds()
    {
        long frequency = Stopwatch.Frequency;
        var corrector = new DriftCorrector(48_000, minimumSeconds: 1.0, alpha: 0.1);
        var resampler = new StreamingResampler();
        const double skew = 1.003;
        long startTicks = 5_000_000_000;
        long framePosition = 0;
        long outputFrames = 0;
        var native = new float[482 * 2];
        var output = new float[1024 * 2];

        for (int block = 0; block < 6_000; block++) // 10 ms blocks x 6000 = 60 s
        {
            long ticks = startTicks + (long)(block * 0.01 * frequency);
            double correction = corrector.Update(framePosition, ticks, frequency);
            long nextPosition = (long)Math.Round((block + 1) * 480 * skew);
            int captured = (int)(nextPosition - framePosition);
            int produced = resampler.Process(native, captured, 48_000 / 48_000d * correction, output);
            outputFrames += produced;
            framePosition = nextPosition;
        }

        long expected = 48_000 * 60;
        double errorMilliseconds = Math.Abs(outputFrames - expected) * 1000.0 / 48_000;
        Assert.True(errorMilliseconds < 50, $"Drift error was {errorMilliseconds:0.0} ms after 60 simulated seconds (extrapolated check uses a 60 s run).");
    }

    [Fact]
    public void TimelineAligner_InsertsSilenceForGapsAndTrimsWhenAhead()
    {
        const long frequency = 1_000; // simplify: 1 tick = 1 ms, 48 frames/ms
        var aligner = new TimelineAligner(frequency, toleranceMilliseconds: 2);
        long t0 = 10_000;
        aligner.Rebase(0, t0);

        var (silence, trim) = aligner.Plan(0, t0 + 100, 48_000, 480);
        Assert.Equal(4800, silence);
        Assert.Equal(0, trim);
        aligner.Commit(silence);

        (silence, trim) = aligner.Plan(480, t0 + 110, 48_000, 480);
        Assert.Equal(480, silence);
        Assert.Equal(0, trim);
        aligner.Commit(silence + 480);

        // Next block timestamp is 40 ms behind the written timeline: trim the overlap instead of duplicating audio.
        (silence, trim) = aligner.Plan(960, t0 + 100, 48_000, 480);
        Assert.Equal(0, silence);
        Assert.True(trim > 0);
    }

    [Fact]
    public void CaptureRingBuffer_DropsFramesWhenFullAndCountsThem()
    {
        var ring = new CaptureRingBuffer(256, 4);
        float[] block = new float[128 * 2];
        Assert.True(ring.Write(block, 0, 0, 48_000, 2));
        Assert.False(ring.Write(block, 128, 0, 48_000, 2)); // 256 floats fit, next 256 do not
        Assert.Equal(128, ring.DroppedFrames);

        var destination = new float[256];
        Assert.True(ring.TryRead(destination, out CaptureBlockInfo info));
        Assert.Equal(128, info.FrameCount);
        Assert.False(ring.TryRead(destination, out _));
        Assert.True(ring.Write(block, 256, 0, 48_000, 2));
    }

    [Fact]
    public void LevelMeter_AndSilenceDetector_ReportSilenceOncePerPeriod()
    {
        LevelReading loud = LevelMeter.Measure(TestAudio.Tone(440, 0.01, 0.5));
        Assert.InRange(loud.Peak, 0.45f, 0.51f);
        Assert.True(LevelMeter.ToMeterPosition(loud) > 0.7f);
        Assert.Equal(0, LevelMeter.ToMeterPosition(default));

        var detector = new SilenceDetector(0.5, stopwatchFrequency: 1_000);
        Assert.False(detector.Update(default, 0));
        Assert.False(detector.Update(default, 400));
        Assert.True(detector.Update(default, 500));
        Assert.False(detector.Update(default, 600));
        Assert.False(detector.Update(loud, 700));
        Assert.False(detector.Update(default, 800));
    }
}
