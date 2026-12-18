using System.Diagnostics;
using System.Text.Json;
using SystemAudioRecording.Audio.Linux;
using SystemAudioRecording.Core.Audio;
using Xunit;

namespace SystemAudioRecording.Integration.Tests;

/// <summary>
/// PulseMonitorStreamSource must keep its playout delay bounded: a small prebuffer absorbs jitter,
/// a late chunk fills in without adding permanent delay, and chunks that would push the delay
/// beyond the bound are dropped and counted. R6 requires the track offset to stay under 50 ms.
/// </summary>
public class PulseJitterBufferTests
{
    [Fact]
    public void LateChunk_DoesNotGrowDelayPermanently()
    {
        var policy = new JitterBufferPolicy(sampleRate: 48_000, chunkFrames: 960, prebufferMs: 40, maxDelayMs: 50);
        for (int i = 0; i < 6; i++)
            policy.OnLateChunk();
        Assert.Equal(6, policy.LateCatchUps);
        Assert.True(policy.PrebufferChunks >= 1, "Prebuffer must hold at least one chunk.");
        Assert.True(policy.PrebufferMs <= 50, "Prebuffer must stay within the R6 50 ms bound.");
        Assert.True(policy.MaxQueuedChunks * 20 <= 50, $"Queue bound {policy.MaxQueuedChunks * 20} ms exceeds 50 ms.");
    }

    [Fact]
    public void BurstOverrun_IsDroppedAndCounted()
    {
        var policy = new JitterBufferPolicy(sampleRate: 48_000, chunkFrames: 960, prebufferMs: 40, maxDelayMs: 50);
        (int Keep, int Drop) result = policy.PlanBurst(4);
        Assert.Equal(4, result.Keep + result.Drop);
        Assert.True(result.Drop >= 1, "A 4-chunk burst into a 50 ms bound must drop at least one chunk.");
        Assert.Equal(result.Drop, policy.DroppedChunks);
    }

    [Fact]
    public void NormalArrival_DropsNothing()
    {
        var policy = new JitterBufferPolicy(sampleRate: 48_000, chunkFrames: 960, prebufferMs: 40, maxDelayMs: 50);
        for (int i = 0; i < 100; i++)
            policy.OnChunkArrived();
        Assert.Equal(0, policy.DroppedChunks);
        Assert.Equal(0, policy.LateCatchUps);
    }

    [Fact]
    public void JitterBuffer_EnqueueOverLimit_DropsOldestAndCounts()
    {
        var policy = new JitterBufferPolicy(sampleRate: 48_000, chunkFrames: 960, prebufferMs: 1, maxDelayMs: 50);
        var buffer = new MonitorJitterBuffer(policy);
        for (int i = 0; i < 10; i++)
        {
            buffer.Enqueue(new StampedChunk(i, new float[960 * 2]));
            buffer.TryDequeue(out _); // playout keeps pace, queue holds one chunk
        }
        // Stop playing out: queue fills to the bound, extra arrivals drop the oldest.
        for (int i = 10; i < 20; i++)
            buffer.Enqueue(new StampedChunk(i, new float[960 * 2]));
        Assert.True(buffer.Count <= policy.MaxQueuedChunks, $"Queue grew to {buffer.Count}, bound is {policy.MaxQueuedChunks}.");
        Assert.True(policy.DroppedChunks > 0, "Overflow must be counted as dropped chunks.");
    }

    [Fact]
    public async Task StreamWithBurstyDelivery_DelayStaysBounded()
    {
        // A fake monitor-stream parec that delivers every 5th chunk together with the next four,
        // i.e. bursty. Through the real PulseMonitorStreamSource pipeline the frame clock must
        // never run more than 50 ms ahead of the wall (timestamp) clock.
        string temp = Path.Combine(Path.GetTempPath(), "sar_jitter_tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(temp);
        try
        {
            const string fakeParec = """
                #!/usr/bin/env python3
                import math, os, time
                rate = 48000
                chunk_frames = 960
                buf = bytearray(chunk_frames * 4)
                n = 0
                held = []
                start = time.monotonic()
                next_due = start
                while n < rate * 8:
                    chunk_index = n // chunk_frames
                    for f in range(chunk_frames):
                        v = int(0.2 * 32767 * math.sin(2 * math.pi * 440 * ((n + f) % rate) / rate))
                        b = v.to_bytes(2, "little", signed=True)
                        buf[f * 4:f * 4 + 2] = b
                        buf[f * 4 + 2:f * 4 + 4] = b
                    marker = ((chunk_index % 16) + 1) * 2000
                    mb = marker.to_bytes(2, "little", signed=True)
                    buf[0:2] = mb
                    buf[2:4] = mb
                    # Chunks 0-3 of every 15 are withheld and arrive together with chunk 4:
                    # a 100 ms burst of 5 chunks, while the capture clock stays real-time.
                    if chunk_index % 15 < 4:
                        held.append(bytes(buf))
                    else:
                        for h in held:
                            os.write(1, h)
                        held.clear()
                        os.write(1, bytes(buf))
                    n += chunk_frames
                    next_due += chunk_frames / rate
                    delay = next_due - time.monotonic()
                    if delay > 0:
                        time.sleep(delay)
                """;
            string parecPath = Path.Combine(temp, "parec");
            File.WriteAllText(parecPath, fakeParec);
            if (!OperatingSystem.IsWindows())
                File.SetUnixFileMode(parecPath, UnixFileMode.UserExecute | UnixFileMode.UserRead | UnixFileMode.UserWrite);

            const string fakePactl = """
                #!/usr/bin/env python3
                import json, sys
                args = sys.argv[1:]
                if args == ["info"]:
                    print("Server Name: pulseaudio")
                    print("Default Sink: sar_out")
                    sys.exit(0)
                if len(args) >= 4 and args[0] == "-f" and args[1] == "json":
                    if args[3] == "sink-inputs":
                        print(json.dumps([{
                            "index": 11, "sink": 0, "corked": False,
                            "properties": {
                                "application.name": "system",
                                "media.name": "Playback",
                                "application.process.binary": "system",
                                "application.process.id": str(1),
                            },
                        }]))
                    elif args[3] == "sinks":
                        print(json.dumps([{"index": 0, "name": "sar_out", "description": "Fake Speaker"}]))
                    elif args[3] == "sources":
                        print(json.dumps([{"index": 90, "name": "sar_out.monitor", "description": "Monitor", "monitor_of_sink": 0}]))
                    sys.exit(0)
                sys.exit(0)
                """;
            string pactlPath = Path.Combine(temp, "pactl");
            File.WriteAllText(pactlPath, fakePactl);
            if (!OperatingSystem.IsWindows())
                File.SetUnixFileMode(pactlPath, UnixFileMode.UserExecute | UnixFileMode.UserRead | UnixFileMode.UserWrite);

            var source = new PulseMonitorStreamSource(new PulseClient(pactlPath), parecPath, "system", "System");
            var collector = new DelayCollectingSink();
            source.Start(collector);
            await Task.Delay(4_500, TestContext.Current.CancellationToken);
            source.Stop();

            Assert.True(collector.Writes.Count > 50, $"Too few writes: {collector.Writes.Count}");
            // Every non-silent write carries a chunk marker (chunk index mod 16), so the playout
            // delay in chunks is the written frame index minus the captured chunk index. The
            // constant stream-start offset is subtracted by measuring the spread of the delay.
            int minDelayChunks = int.MaxValue;
            int maxDelayChunks = int.MinValue;
            int marked = 0;
            foreach (WriteRecord write in collector.Writes)
            {
                int marker = (int)Math.Round(write.Marker * 32768 / 2000) - 1;
                if (marker < 0 || marker > 15)
                    continue;
                marked++;
                long writtenChunk = write.FirstFrame / 960;
                int delay = (int)((((writtenChunk - marker + 8) % 16) + 16) % 16) - 8;
                minDelayChunks = Math.Min(minDelayChunks, delay);
                maxDelayChunks = Math.Max(maxDelayChunks, delay);
            }
            Assert.True(marked > 50, $"Too few marked writes: {marked}");
            int spread = maxDelayChunks - minDelayChunks;
            Assert.True(spread * 20 < 50,
                $"Queue delay must stay under 50 ms; spread was {spread} chunks ({spread * 20} ms), min={minDelayChunks}, max={maxDelayChunks}, marked={marked}.");
            Assert.True(source.DroppedChunkCount > 0, "Bursty delivery must register dropped chunks.");
            Assert.True(source.DroppedFrames > 0, "Dropped chunks must appear in the dropped-frame count.");
            Assert.Equal(source.DroppedChunkCount * 960, source.DroppedFrames);
        }
        finally
        {
            Directory.Delete(temp, recursive: true);
        }
    }

    private sealed record WriteRecord(long FirstFrame, long TimestampTicks, int Frames, float Marker);

    private sealed class DelayCollectingSink : IAudioSink
    {
        public List<WriteRecord> Writes { get; } = [];
        public long DroppedFrames => 0;
        public bool Write(ReadOnlySpan<float> samples, long firstFrame, long startTimestampTicks, int sampleRate, int channels)
        {
            Writes.Add(new WriteRecord(firstFrame, startTimestampTicks, samples.Length / channels, samples[0]));
            return true;
        }
    }
}
