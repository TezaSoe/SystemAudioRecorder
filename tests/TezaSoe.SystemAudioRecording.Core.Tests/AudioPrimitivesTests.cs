using System.Diagnostics;
using TezaSoe.SystemAudioRecording.Core.Audio;
using TezaSoe.SystemAudioRecording.Core.Models;
using Xunit;

namespace TezaSoe.SystemAudioRecording.Core.Tests;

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
    public void DriftCorrector_BurstyDeliveryDropsAndTimestampSlips_KeepTonePitchExact()
    {
        long frequency = Stopwatch.Frequency;
        const int sampleRate = 48_000;
        var corrector = new DriftCorrector(sampleRate);
        var resampler = new StreamingResampler();
        long startTicks = 3_000_000_000;
        const int blockFrames = 480; // 10 ms
        const int totalBlocks = 800; // 8 s
        long framePosition = 0;
        long timestampTicks = startTicks;
        long inputFrame = 0;
        var input = new float[blockFrames * 2];
        var output = new float[blockFrames * 2];
        var resampled = new float[(blockFrames + 8) * 2];
        var producedSamples = new List<float>(totalBlocks * blockFrames * 2);

        for (int block = 0; block < totalBlocks; block++)
        {
            int frames = blockFrames;
            long timestampAdvanceTicks = (long)(0.01 * frequency);
            long frameAdvance = blockFrames;

            // A 5 ms timestamp slip at 0.4 s makes the cumulative frame/timestamp ratio 1.005 at
            // 1 s, which used to latch as a 0.5% clock skew and detune the tone to 995 Hz.
            if (block == 40)
                timestampAdvanceTicks -= (long)(0.005 * frequency);
            // A dropped chunk shows up as a timestamp gap over one delivered block.
            if (block == 150)
                timestampAdvanceTicks += (long)(0.02 * frequency);
            // A dropped block shows up as a frame-position skip for the same timestamp span.
            if (block == 250)
                frameAdvance += blockFrames;
            // A burst delivers two blocks 2 ms apart, then the next one 18 ms later.
            if (block == 320)
                timestampAdvanceTicks = (long)(0.002 * frequency);
            if (block == 321)
                timestampAdvanceTicks = (long)(0.018 * frequency);
            // A repeated timestamp (slip to zero interval) followed by a catch-up interval.
            if (block == 450)
                timestampAdvanceTicks = 0;
            if (block == 451)
                timestampAdvanceTicks = (long)(0.02 * frequency);

            timestampTicks += timestampAdvanceTicks;
            framePosition += frameAdvance;

            for (int i = 0; i < frames; i++, inputFrame++)
            {
                float value = (float)(Math.Sin(2 * Math.PI * 1000 * inputFrame / sampleRate) * 0.4);
                input[i * 2] = value;
                input[i * 2 + 1] = value;
            }

            double correction = corrector.Update(framePosition, timestampTicks, frequency);
            int produced = resampler.Process(input, frames, correction, resampled);
            producedSamples.AddRange(resampled.AsSpan(0, produced * 2).ToArray());
        }

        double measured = MeasurePitch(producedSamples.ToArray(), 2.0, 7.0, sampleRate);
        Assert.InRange(measured, 999.5, 1000.5); // 0.05% of 1000 Hz
        Assert.InRange(corrector.EstimatedSkew, 0.9995, 1.0005);
    }

    [Theory]
    [InlineData(1.001)]
    [InlineData(0.999)]
    public void DriftCorrector_RealClockDifference_IsCorrectedOverTime(double sourceSkew)
    {
        long frequency = Stopwatch.Frequency;
        const int sampleRate = 48_000;
        var corrector = new DriftCorrector(sampleRate);
        var resampler = new StreamingResampler();
        long startTicks = 7_000_000_000;
        const int nominalBlockFrames = 480; // 10 ms
        const int totalBlocks = 2000; // 20 s
        long framePosition = 0;
        long inputFrame = 0;
        var input = new float[(nominalBlockFrames + 8) * 2];
        var resampled = new float[(nominalBlockFrames + 16) * 2];
        var producedSamples = new List<float>(totalBlocks * nominalBlockFrames * 2);
        double previousSkew = 1.0;

        for (int block = 0; block < totalBlocks; block++)
        {
            long targetFrame = (long)Math.Round((block + 1) * (double)nominalBlockFrames * sourceSkew);
            int frames = (int)(targetFrame - framePosition);
            framePosition = targetFrame;
            long timestampTicks = startTicks + (long)((block + 1) * 0.01 * frequency);

            // A 1000 Hz tone in real time; the source's sample clock runs at sampleRate * sourceSkew.
            for (int i = 0; i < frames; i++, inputFrame++)
            {
                float value = (float)(Math.Sin(2 * Math.PI * 1000 * inputFrame / (sampleRate * sourceSkew)) * 0.4);
                input[i * 2] = value;
                input[i * 2 + 1] = value;
            }

            double correction = corrector.Update(framePosition, timestampTicks, frequency);
            double skew = corrector.EstimatedSkew;
            if (block < 498)
                Assert.Equal(1.0, skew); // no correction before the minimum measurement window
            // The correction must approach the real skew gradually, never overshoot it.
            Assert.True(skew >= Math.Min(1.0, sourceSkew) - 0.0001 && skew <= Math.Max(1.0, sourceSkew) + 0.0001,
                $"Bogus estimate {skew} for real skew {sourceSkew} at block {block}.");
            Assert.True(Math.Abs(skew - previousSkew) <= 0.0002,
                $"Skew jumped from {previousSkew} to {skew} in one update at block {block}; correction must change gradually.");
            previousSkew = skew;

            int produced = resampler.Process(input, frames, correction, resampled);
            producedSamples.AddRange(resampled.AsSpan(0, produced * 2).ToArray());
        }

        Assert.True(corrector.HasEstimate);
        Assert.InRange(corrector.EstimatedSkew, sourceSkew - 0.0002, sourceSkew + 0.0002);
        double measured = MeasurePitch(producedSamples.ToArray(), 12.0, 19.0, sampleRate);
        Assert.InRange(measured, 999.5, 1000.5); // 0.05% of 1000 Hz
        double expectedFrames = 20.0 * sampleRate;
        double producedFrames = producedSamples.Count / 2;
        Assert.True(Math.Abs(producedFrames - expectedFrames) < sampleRate * 0.02,
            $"Output had {producedFrames} frames over 20 s instead of {expectedFrames}.");
    }

    private static double MeasurePitch(float[] stereoInterleaved, double fromSeconds, double toSeconds, int sampleRate)
    {
        int start = (int)(fromSeconds * sampleRate);
        int end = Math.Min(stereoInterleaved.Length / 2, (int)(toSeconds * sampleRate));
        double firstCrossing = double.NaN;
        double lastCrossing = double.NaN;
        int crossings = 0;
        for (int i = start + 1; i < end; i++)
        {
            float previous = stereoInterleaved[(i - 1) * 2];
            float current = stereoInterleaved[i * 2];
            if (previous <= 0 && current > 0)
            {
                double crossing = (i - 1) + (double)(-previous) / (current - previous);
                if (double.IsNaN(firstCrossing))
                    firstCrossing = crossing;
                lastCrossing = crossing;
                crossings++;
            }
        }

        Assert.True(crossings > 10, $"Too few zero crossings ({crossings}).");
        return (crossings - 1) * sampleRate / (lastCrossing - firstCrossing);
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
    public async Task TimelineMixer_WritesExactlyTheLongestInputFrameCount()
    {
        using var folder = new TempFolder();
        int shortFrames = 60_123;
        int longFrames = 93_457;

        async Task WriteTrack(string path, int frames, float frequency)
        {
            await using var writer = new WavWriter(path);
            writer.WriteFrames(TestAudio.Tone(frequency, frames / 48_000.0, 0.3f), frames);
            await writer.FinishAsync();
        }

        string a = folder.File("a.wav");
        string b = folder.File("b.wav");
        string mixed = folder.File("mixed.wav");
        await WriteTrack(a, shortFrames, 440);
        await WriteTrack(b, longFrames, 880);

        await TimelineMixer.MixFilesAsync(new[] { a, b }, mixed);

        using var reader = new WavReader(mixed);
        Assert.Equal(longFrames, reader.FrameCount);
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
