using System.Diagnostics;
using TezaSoe.SystemAudioRecording.Audio.Linux;
using TezaSoe.SystemAudioRecording.Core.Audio;
using Xunit;

namespace TezaSoe.SystemAudioRecording.Integration.Tests;

public class PulseBufferAlignmentTests
{
    [Fact]
    public void DefaultPolicy_Uses100MsTargetAnd200MsMaximum()
    {
        var policy = new JitterBufferPolicy(48_000, 960);
        Assert.Equal(100, policy.PrebufferMs);
        Assert.Equal(200, policy.MaxDelayMs);
        Assert.Equal(5, policy.PrebufferChunks);
        Assert.Equal(9, policy.MaxQueuedChunks);

        var buffer = new MonitorJitterBuffer(policy);
        for (int i = 0; i < policy.MaxQueuedChunks; i++)
            buffer.Enqueue(new StampedChunk(i, new float[960 * 2]));
        Assert.Equal(0, policy.DroppedChunks);
        Assert.Equal(policy.MaxQueuedChunks, buffer.Count);

        buffer.Enqueue(new StampedChunk(policy.MaxQueuedChunks, new float[960 * 2]));
        Assert.Equal(1, policy.DroppedChunks);
        Assert.Equal(policy.MaxQueuedChunks, buffer.Count);
    }

    [Fact]
    public async Task BurstyDelivery_TimestampsFollowCaptureTime_AndOnlyOverMaxBurstsDrop()
    {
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
                with open(os.path.join(os.path.dirname(__file__), "parec_start_ns"), "w") as f:
                    f.write(str(time.monotonic_ns()))
                next_due = start
                while n < rate * 12:
                    chunk_index = n // chunk_frames
                    for f in range(chunk_frames):
                        v = int(0.2 * 32767 * math.sin(2 * math.pi * 440 * ((n + f) % rate) / rate))
                        b = v.to_bytes(2, "little", signed=True)
                        buf[f * 4:f * 4 + 2] = b
                        buf[f * 4 + 2:f * 4 + 4] = b
                    marker = ((chunk_index % 128) + 1) * 250
                    mb = marker.to_bytes(2, "little", signed=True)
                    buf[0:2] = mb
                    buf[2:4] = mb
                    chunk = bytes(buf)
                    if chunk_index < 75:
                        # 100 ms bursts: chunks 0-3 are withheld and sent with chunk 4.
                        if chunk_index % 5 == 4:
                            for h in held:
                                os.write(1, h)
                            held.clear()
                            os.write(1, chunk)
                        else:
                            held.append(chunk)
                    elif chunk_index < 91:
                        # 320 ms stall: chunks 75-90 arrive together, above the 200 ms maximum.
                        held.append(chunk)
                        if chunk_index == 90:
                            for h in held:
                                os.write(1, h)
                            held.clear()
                    else:
                        if (chunk_index - 91) % 5 == 4:
                            for h in held:
                                os.write(1, h)
                            held.clear()
                            os.write(1, chunk)
                        else:
                            held.append(chunk)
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
            var collector = new AlignmentSink();
            long startTicks = Stopwatch.GetTimestamp();
            source.Start(collector);
            await Task.Delay(4_500, TestContext.Current.CancellationToken);
            source.Stop();

            // Leading silence equal to the source's own startup (discovery plus the fake parec
            // process launch) is correct A1 behaviour and anchors the timeline at Start(); playout
            // delay is measured from when the source process actually started.
            long parecStartNs = long.Parse(File.ReadAllText(Path.Combine(temp, "parec_start_ns")));
            double frequency = Stopwatch.Frequency;
            double startupTicks = Math.Max(0,
                parecStartNs * (frequency / 1_000_000_000.0) - startTicks);
            double startupMs = startupTicks * 1000 / frequency;

            Assert.True(collector.Writes.Count > 180, $"Too few writes: {collector.Writes.Count}");
            var marked = new List<(WriteRecord Write, long Chunk)>();
            int previousMarker = -1;
            long unwrapped = 0;
            foreach (WriteRecord write in collector.Writes)
            {
                int marker = (int)Math.Round(write.Marker * 32768 / 250) - 1;
                if (marker < 0 || marker > 127)
                    continue;
                if (previousMarker >= 0)
                {
                    int delta = ((marker - previousMarker + 64) % 128 + 128) % 128 - 64;
                    unwrapped += delta;
                }
                previousMarker = marker;
                marked.Add((write, unwrapped));
            }
            Assert.True(marked.Count > 150, $"Too few marked writes: {marked.Count}");

            // Chunks 0-74 arrived in 100 ms bursts (within the 200 ms maximum), so none may be lost.
            var seen = marked.Select(m => m.Chunk).ToHashSet();
            for (long chunk = 0; chunk < 75; chunk++)
                Assert.Contains(chunk, seen);
            // The 320 ms burst must overflow the maximum and register drops.
            Assert.True(source.DroppedChunkCount > 0, "A burst above 200 ms must register dropped chunks.");
            Assert.Equal(source.DroppedChunkCount * 960, source.DroppedFrames);

            // Timestamps follow capture time (chunk index), not delayed playout time.
            WriteRecord first = marked[0].Write;
            long firstChunk = marked[0].Chunk;
            double maxTimestampErrorMs = 0;
            double minDelayMs = double.MaxValue;
            double maxDelayMs = 0;
            foreach ((WriteRecord write, long chunk) in marked)
            {
                double expectedTimestamp = first.TimestampTicks + (chunk - firstChunk) * 960.0 / 48_000.0 * frequency;
                double errorMs = Math.Abs(write.TimestampTicks - expectedTimestamp) * 1000 / frequency;
                maxTimestampErrorMs = Math.Max(maxTimestampErrorMs, errorMs);
                double delayMs = (write.ArrivalTicks - write.TimestampTicks - startupTicks) * 1000 / frequency;
                minDelayMs = Math.Min(minDelayMs, delayMs);
                maxDelayMs = Math.Max(maxDelayMs, delayMs);
            }
            Assert.True(maxTimestampErrorMs < 50,
                $"Track alignment error must stay under 50 ms; was {maxTimestampErrorMs:F1} ms.");
            Assert.True(minDelayMs >= 60,
                $"Timestamps must subtract the buffered delay; minimum playout delay was {minDelayMs:F1} ms.");
            Assert.True(maxDelayMs <= 300,
                $"Playout delay must stay near the 200 ms maximum; was {maxDelayMs:F1} ms (source startup {startupMs:F1} ms excluded).");
        }
        finally
        {
            Directory.Delete(temp, recursive: true);
        }
    }

    private sealed record WriteRecord(long FirstFrame, long TimestampTicks, int Frames, float Marker, long ArrivalTicks);

    private sealed class AlignmentSink : IAudioSink
    {
        public List<WriteRecord> Writes { get; } = [];
        public long DroppedFrames => 0;
        public bool Write(ReadOnlySpan<float> samples, long firstFrame, long startTimestampTicks, int sampleRate, int channels)
        {
            Writes.Add(new WriteRecord(firstFrame, startTimestampTicks, samples.Length / channels, samples[0], Stopwatch.GetTimestamp()));
            return true;
        }
    }
}
