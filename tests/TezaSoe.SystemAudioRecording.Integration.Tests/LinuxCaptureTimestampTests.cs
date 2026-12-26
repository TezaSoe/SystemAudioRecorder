using System.Diagnostics;
using TezaSoe.SystemAudioRecording.Audio.Linux;
using TezaSoe.SystemAudioRecording.Core.Audio;
using TezaSoe.SystemAudioRecording.Core.Models;
using Xunit;

namespace TezaSoe.SystemAudioRecording.Integration.Tests;

/// <summary>
/// ParecAudioSource must stamp chunks with the real (smoothed, latency-corrected) monotonic arrival
/// time, not with start + frames / rate, so that TimelineAligner can insert silence for gaps and the
/// recorded duration tracks the wall clock even when parec delivers slower than real time.
/// </summary>
public class LinuxCaptureTimestampTests
{
    private const string FakeParec = """
        #!/usr/bin/env python3
        import math, os, time
        speed = float(os.environ.get("SAR_TS_SPEED", "1.0"))
        stall_at_s = float(os.environ.get("SAR_TS_STALL_AT_S", "-1"))
        stall_ms = float(os.environ.get("SAR_TS_STALL_MS", "0"))
        run_s = float(os.environ.get("SAR_TS_RUN_S", "120"))
        startup_ms = float(os.environ.get("SAR_TS_STARTUP_MS", "0"))
        if startup_ms > 0:
            time.sleep(startup_ms / 1000.0)
        rate = 48000
        chunk_frames = 960
        buf = bytearray(chunk_frames * 4)
        n = 0
        start = time.monotonic()
        next_due = start
        stall_done = False
        while time.monotonic() - start < run_s:
            if not stall_done and stall_at_s >= 0 and (n / rate) >= stall_at_s:
                time.sleep(stall_ms / 1000.0)
                # A real source has nothing to deliver during the stall: push the schedule
                # forward so the missed frames are never caught up.
                next_due += stall_ms / 1000.0
                stall_done = True
            for f in range(chunk_frames):
                v = int(0.2 * 32767 * math.sin(2 * math.pi * 440 * ((n + f) % rate) / rate))
                b = v.to_bytes(2, "little", signed=True)
                buf[f * 4:f * 4 + 2] = b
                buf[f * 4 + 2:f * 4 + 4] = b
            os.write(1, bytes(buf))
            n += chunk_frames
            next_due += chunk_frames / (rate * speed)
            delay = next_due - time.monotonic()
            if delay > 0:
                time.sleep(delay)
        """;

    private sealed record WriteRecord(long FirstFrame, long TimestampTicks, int Frames, long ArrivalTicks);

    private sealed class CollectingSink : IAudioSink
    {
        public List<WriteRecord> Writes { get; } = [];
        public long DroppedFrames => 0;
        public bool Write(ReadOnlySpan<float> samples, long firstFrame, long startTimestampTicks, int sampleRate, int channels)
        {
            Writes.Add(new WriteRecord(firstFrame, startTimestampTicks, samples.Length / channels, Stopwatch.GetTimestamp()));
            return true;
        }
    }

    private static string WriteFakeParec(string directory)
    {
        string path = Path.Combine(directory, "fake_ts_parec.py");
        File.WriteAllText(path, FakeParec);
        if (!OperatingSystem.IsWindows())
            File.SetUnixFileMode(path, UnixFileMode.UserExecute | UnixFileMode.UserRead | UnixFileMode.UserWrite);
        return path;
    }

    private static IAudioSource CreateSource(string parec, bool resilient)
    {
        if (!resilient)
            return new ParecAudioSource(parec, "sar_out.monitor", RecordingSourceKind.System, "system", "System");
        var choice = new ParecDeviceChoice(true, "sar_out.monitor", "Fake output", "No audio output device is available.");
        return new ResilientParecSource(parec, "system", "System", RecordingSourceKind.System, choice, _ => Task.FromResult(choice));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SlowDelivery_TimestampsTrackWallClock(bool resilient)
    {
        // The fake parec delivers only 80% of real time: 2 s of wall clock yields ~1.6 s of frames.
        string temp = Path.Combine(Path.GetTempPath(), "sar_ts_tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(temp);
        try
        {
            Environment.SetEnvironmentVariable("SAR_TS_SPEED", "0.8");
            string parec = WriteFakeParec(temp);
            using IAudioSource source = CreateSource(parec, resilient);
            var sink = new CollectingSink();
            source.Start(sink);
            await Task.Delay(2_000, TestContext.Current.CancellationToken);
            source.Stop();

            Assert.True(sink.Writes.Count > 10, $"Too few writes: {sink.Writes.Count}");
            // Measure wall time between the first and the last delivered block, so the fake parec's
            // process startup and the Stop teardown are not counted as recorded time.
            double wall = (sink.Writes[^1].ArrivalTicks - sink.Writes[0].ArrivalTicks) / (double)Stopwatch.Frequency;
            long deliveredFrames = sink.Writes.Sum(w => (long)w.Frames);
            double deliveredSeconds = deliveredFrames / 48_000.0;
            // The last block arrives at the end of that span, so leave it out of the rate check.
            double deliveredInSpan = (deliveredFrames - sink.Writes[^1].Frames) / 48_000.0;
            Assert.True(deliveredInSpan < wall * 0.9, $"Fake parec should deliver ~80% of real time; delivered {deliveredInSpan:F2} s of {wall:F2} s wall.");

            long lastFrameEnd = sink.Writes.Max(w => w.FirstFrame + w.Frames);
            double frameClockSeconds = lastFrameEnd / 48_000.0;
            long firstTimestamp = sink.Writes[0].TimestampTicks;
            long lastTimestamp = sink.Writes[^1].TimestampTicks;
            double timestampClockSeconds = (lastTimestamp - firstTimestamp) / (double)Stopwatch.Frequency;

            Assert.InRange(deliveredInSpan / wall, 0.75, 0.87);
            Assert.True(Math.Abs(frameClockSeconds - deliveredSeconds) < 0.02,
                "Frame positions must still track delivered audio.");
            // The old code produced timestampClock == frameClock == deliveredSeconds, a ~400 ms error here.
            Assert.True(Math.Abs(timestampClockSeconds - wall) < 0.1,
                $"Timestamps must track the wall clock within 100 ms; got {timestampClockSeconds:F3} s vs {wall:F3} s wall.");
        }
        finally
        {
            Environment.SetEnvironmentVariable("SAR_TS_SPEED", null);
            Directory.Delete(temp, recursive: true);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task OneSecondStall_TimestampsSpanTheGap(bool resilient)
    {
        // 1 s of audio, a 1 s stall, then more audio: wall ~3 s, delivered ~2 s, timestamps must span ~3 s.
        string temp = Path.Combine(Path.GetTempPath(), "sar_ts_tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(temp);
        try
        {
            Environment.SetEnvironmentVariable("SAR_TS_STALL_AT_S", "1.0");
            Environment.SetEnvironmentVariable("SAR_TS_STALL_MS", "1000");
            string parec = WriteFakeParec(temp);
            using IAudioSource source = CreateSource(parec, resilient);
            var sink = new CollectingSink();
            long wallStart = Stopwatch.GetTimestamp();
            source.Start(sink);
            await Task.Delay(3_200, TestContext.Current.CancellationToken);
            source.Stop();
            long wallEnd = Stopwatch.GetTimestamp();
            double wall = (wallEnd - wallStart) / (double)Stopwatch.Frequency;
            Assert.True(wall > 2.8, $"Wall clock too short: {wall:F2} s");

            // Measure the wall span between the first and the last delivered block, so the fake
            // parec's process startup and the Stop teardown (leading silence) are not counted.
            double deliveryWall = (sink.Writes[^1].ArrivalTicks - sink.Writes[0].ArrivalTicks) / (double)Stopwatch.Frequency;
            long deliveredFrames = sink.Writes.Sum(w => (long)w.Frames);
            double deliveredSeconds = deliveredFrames / 48_000.0;
            Assert.True(deliveredSeconds < deliveryWall - 0.5, $"Stall should leave a frame deficit; delivered {deliveredSeconds:F2} s of {deliveryWall:F2} s.");

            long firstTimestamp = sink.Writes[0].TimestampTicks;
            long lastTimestamp = sink.Writes[^1].TimestampTicks;
            double timestampClockSeconds = (lastTimestamp - firstTimestamp) / (double)Stopwatch.Frequency;
            Assert.True(Math.Abs(timestampClockSeconds - deliveryWall) < 0.15,
                $"Timestamps must span the stall within 150 ms; got {timestampClockSeconds:F3} s vs {deliveryWall:F3} s wall.");
        }
        finally
        {
            Environment.SetEnvironmentVariable("SAR_TS_STALL_AT_S", null);
            Environment.SetEnvironmentVariable("SAR_TS_STALL_MS", null);
            Directory.Delete(temp, recursive: true);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task StartupDelay_FirstTimestampAnchorsToFirstAudioArrival(bool resilient)
    {
        string temp = Path.Combine(Path.GetTempPath(), "sar_ts_tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(temp);
        try
        {
            Environment.SetEnvironmentVariable("SAR_TS_STARTUP_MS", "250");
            string parec = WriteFakeParec(temp);
            using IAudioSource source = CreateSource(parec, resilient);
            var sink = new CollectingSink();
            source.Start(sink);
            await Task.Delay(900, TestContext.Current.CancellationToken);
            source.Stop();

            Assert.NotEmpty(sink.Writes);
            double startupError = (sink.Writes[0].ArrivalTicks - sink.Writes[0].TimestampTicks) / (double)Stopwatch.Frequency;
            Assert.True(Math.Abs(startupError) < 0.05,
                $"First chunk timestamp must match its arrival, not include process start-up; got {startupError:F3} s.");
        }
        finally
        {
            Environment.SetEnvironmentVariable("SAR_TS_STARTUP_MS", null);
            Directory.Delete(temp, recursive: true);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SlightlyFastClock_TimestampsStillTrackWallClock(bool resilient)
    {
        // A clock 0.1% off must still track the wall clock within 100 ms.
        string temp = Path.Combine(Path.GetTempPath(), "sar_ts_tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(temp);
        try
        {
            Environment.SetEnvironmentVariable("SAR_TS_SPEED", "1.001");
            string parec = WriteFakeParec(temp);
            using IAudioSource source = CreateSource(parec, resilient);
            var sink = new CollectingSink();
            long wallStart = Stopwatch.GetTimestamp();
            source.Start(sink);
            await Task.Delay(2_500, TestContext.Current.CancellationToken);
            source.Stop();
            long wallEnd = Stopwatch.GetTimestamp();
            double totalWall = (wallEnd - wallStart) / (double)Stopwatch.Frequency;

            // Measure between the first and the last delivered block so the fake parec's process
            // startup and the Stop teardown (leading silence) are not counted.
            double wall = (sink.Writes[^1].ArrivalTicks - sink.Writes[0].ArrivalTicks) / (double)Stopwatch.Frequency;
            long firstTimestamp = sink.Writes[0].TimestampTicks;
            long lastTimestamp = sink.Writes[^1].TimestampTicks;
            double timestampClockSeconds = (lastTimestamp - firstTimestamp) / (double)Stopwatch.Frequency;
            Assert.True(Math.Abs(timestampClockSeconds - wall) < 0.1,
                $"Timestamps must track the wall clock within 100 ms at 0.1% clock error; got {timestampClockSeconds:F3} s vs {wall:F3} s delivery wall ({totalWall:F3} s total).");
        }
        finally
        {
            Environment.SetEnvironmentVariable("SAR_TS_SPEED", null);
            Directory.Delete(temp, recursive: true);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SlightlySlowChunkLoop_KeepsCaptureClock_SoNoSilenceGapsBreakTheTone(bool resilient)
    {
        // A chunk loop that runs ~14% slower than real time (a 20 ms sleep per 20 ms chunk plus
        // scheduling or script overhead) is still a continuous capture stream: the audio samples
        // are contiguous. Timestamps must advance by the chunk duration, not the arrival clock,
        // otherwise TimelineAligner inserts a 2-3 ms silence gap between every chunk and breaks
        // the phase of a steady tone (the intermittent low-amplitude failure of
        // WholeSystemRecording_ThroughLinuxBackend_WritesToneToWav).
        string temp = Path.Combine(Path.GetTempPath(), "sar_ts_tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(temp);
        try
        {
            Environment.SetEnvironmentVariable("SAR_TS_SPEED", "0.88");
            string parec = WriteFakeParec(temp);
            using IAudioSource source = CreateSource(parec, resilient);
            var sink = new CollectingSink();
            source.Start(sink);
            await Task.Delay(1_500, TestContext.Current.CancellationToken);
            source.Stop();

            Assert.True(sink.Writes.Count > 10, $"Too few writes: {sink.Writes.Count}");
            var aligner = new TimelineAligner(Stopwatch.Frequency);
            long silenceFrames = 0;
            foreach (WriteRecord write in sink.Writes)
            {
                (long silence, int trim) = aligner.Plan(write.FirstFrame, write.TimestampTicks, 48_000, write.Frames);
                silenceFrames += silence;
                if (silence > 0)
                {
                    aligner.Commit(silence);
                    aligner.Commit(write.Frames - trim);
                }
                else
                {
                    aligner.Commit(write.Frames - trim);
                }
            }
            Assert.True(silenceFrames == 0,
                $"A slightly slow chunk loop must not make the aligner insert silence between chunks; got {silenceFrames} frames.");

            long chunkTicks = (long)Math.Round(Stopwatch.Frequency * 960 / 48_000.0);
            long maxStepError = 0;
            for (int i = 1; i < sink.Writes.Count; i++)
            {
                long step = sink.Writes[i].TimestampTicks - sink.Writes[i - 1].TimestampTicks;
                maxStepError = Math.Max(maxStepError, Math.Abs(step - chunkTicks));
            }
            double maxStepErrorMs = maxStepError * 1000 / (double)Stopwatch.Frequency;
            Assert.True(maxStepErrorMs < 1.0,
                $"Timestamps must advance by the 20 ms chunk duration; step error up to {maxStepErrorMs:F1} ms.");
        }
        finally
        {
            Environment.SetEnvironmentVariable("SAR_TS_SPEED", null);
            Directory.Delete(temp, recursive: true);
        }
    }
}
