using System.Collections.Concurrent;
using System.Diagnostics;
using TezaSoe.SystemAudioRecording.Core.Audio;
using TezaSoe.SystemAudioRecording.Core.Conversion;
using TezaSoe.SystemAudioRecording.Core.Models;
using TezaSoe.SystemAudioRecording.Core.Recording;
using Xunit;

namespace TezaSoe.SystemAudioRecording.Core.Tests;

// These tests assert wall-clock flush and stop timings and share the engine thread pool
// sizing, so they run serialized with the engine thread pool tests for reliable timing.
[Collection("EngineThreadPool")]
public class RecordingFlushTests
{
    private static RecordingRequest Request(string folder, params RecordingSourceRequest[] sources) =>
        new(folder, OutputMode.Separate, RecordingFormat.Wav, 192, 96, sources);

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

    private static float RampSample(long frame, int channel)
    {
        short pcm = (short)(((frame * 37 + channel * 977) % 60_001) - 30_000);
        return pcm / 32768f;
    }

    private static short EncodedPcm(float sample) =>
        (short)Math.Round(Math.Clamp(sample, -1f, 1f) * 32767f, MidpointRounding.AwayFromZero);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ConcurrentFlush_DoesNotDamageOrShortenTheRecordedRamp(bool flushToDisk)
    {
        using var folder = new TempFolder("sar-flush-race");
        string path = folder.File("ramp.wav");
        const int blockFrames = 480;
        var writer = new WavWriter(path);
        using var stop = new ManualResetEventSlim(false);
        Exception? writerError = null;
        int blocksWritten = 0;
        var writerThread = new Thread(() =>
        {
            try
            {
                var block = new float[blockFrames * 2];
                long frame = 0;
                var elapsed = Stopwatch.StartNew();
                while (elapsed.Elapsed < TimeSpan.FromSeconds(1))
                {
                    for (int f = 0; f < blockFrames; f++, frame++)
                    {
                        block[f * 2] = RampSample(frame, 0);
                        block[f * 2 + 1] = RampSample(frame, 1);
                    }
                    writer.WriteFrames(block, blockFrames);
                    blocksWritten++;
                    Thread.Sleep(1);
                }
            }
            catch (Exception ex)
            {
                writerError = ex;
            }
            finally
            {
                stop.Set();
            }
        });
        var flushThread = new Thread(() =>
        {
            while (!stop.IsSet)
            {
                writer.TryFlushToDisk(target =>
                {
                    if (flushToDisk)
                        RandomAccess.FlushToDisk(target.Handle);
                });
            }
        });
        writerThread.Start();
        flushThread.Start();
        writerThread.Join();
        flushThread.Join();
        Assert.Null(writerError);

        writer.Finish();
        await writer.DisposeAsync();

        long expectedFrames = (long)blocksWritten * blockFrames;
        using var reader = new WavReader(path);
        Assert.Equal(expectedFrames, reader.FrameCount);
        float[] samples = reader.ReadAllForTests();
        Assert.Equal(expectedFrames * 2, samples.Length);
        for (int i = 0; i < samples.Length; i++)
        {
            short expectedPcm = EncodedPcm(RampSample(i / 2, i % 2));
            float expected = expectedPcm / 32768f;
            if (samples[i] != expected)
            {
                Assert.Fail(
                    $"Sample {i} (frame {i / 2}) is {samples[i]}, expected {expected}; "
                    + $"frames in file {reader.FrameCount}, written {expectedFrames}.");
            }
        }
    }

    [Fact]
    public async Task FlushesEveryTrack_FirstAfterAboutOneSecond_ThenEveryTwoSeconds_WithoutOverlap()
    {
        using var folder = new TempFolder("sar-flush");
        var backend = new FakeAudioCaptureBackend();
        var events = new ConcurrentQueue<(string Path, double At)>();
        var marker = Stopwatch.StartNew();
        int active = 0;
        int maxActive = 0;
        var engine = new RecordingEngine(backend, new AudioConversionService(), flushToDisk: target =>
        {
            int now = Interlocked.Increment(ref active);
            int observed;
            do
            {
                observed = Volatile.Read(ref maxActive);
            } while (now > observed && Interlocked.CompareExchange(ref maxActive, now, observed) != observed);
            events.Enqueue((target.Path, marker.Elapsed.TotalSeconds));
            Thread.Sleep(100);
            Interlocked.Decrement(ref active);
        });

        await engine.StartAsync(Request(folder.Path,
            new RecordingSourceRequest(RecordingSourceKind.System),
            new RecordingSourceRequest(RecordingSourceKind.Microphone)));
        await Task.Delay(5_500);
        RecordingResult result = await engine.StopAsync();

        Assert.True(result.Succeeded, result.Message);
        Assert.Equal(1, maxActive);
        var byTrack = events
            .Where(e => e.Path.EndsWith(".part", StringComparison.Ordinal))
            .GroupBy(e => Path.GetFileName(e.Path))
            .ToDictionary(g => g.Key, g => g.Select(e => e.At).OrderBy(t => t).ToList());
        Assert.Equal(2, byTrack.Count);
        foreach (var times in byTrack.Values)
        {
            Assert.True(times.Count >= 3, $"Expected at least 3 flushes, got {times.Count}.");
            Assert.InRange(times[0], 0.8, 1.8);
            for (int i = 1; i < Math.Min(3, times.Count); i++)
                Assert.InRange(times[i] - times[i - 1], 1.6, 2.9);
        }
    }

    [Fact]
    public async Task FiveSecondFlush_DoesNotDelayWorkerOrBlockStop()
    {
        using var folder = new TempFolder("sar-flush");
        var backend = new FakeAudioCaptureBackend();
        var release = new ManualResetEventSlim(false);
        var entered = new ManualResetEventSlim(false);
        string? heldPath = null;
        int flushCalls = 0;
        var engine = new RecordingEngine(backend, new AudioConversionService(), flushToDisk: target =>
        {
            if (!target.Path.EndsWith(".part", StringComparison.Ordinal))
                return;
            heldPath = target.Path;
            entered.Set();
            release.Wait(TimeSpan.FromSeconds(5));
            Interlocked.Increment(ref flushCalls);
        });
        RecordingStatus? latest = null;
        engine.StatusUpdated += s => latest = s;

        try
        {
            await engine.StartAsync(Request(folder.Path,
                new RecordingSourceRequest(RecordingSourceKind.System),
                new RecordingSourceRequest(RecordingSourceKind.Microphone)));
            Assert.True(entered.Wait(TimeSpan.FromSeconds(3)), "The first track flush did not start.");
            Assert.NotNull(heldPath);
            Assert.EndsWith(".part", heldPath, StringComparison.Ordinal);
            await WaitUntilAsync(() => latest is { Elapsed.TotalSeconds: >= 2.2 }, 6_000);
            var stopWatch = Stopwatch.StartNew();
            RecordingResult result = await engine.StopAsync();
            stopWatch.Stop();
            double engineSeconds = latest!.Elapsed.TotalSeconds;

            Assert.True(result.Succeeded, result.Message);
            Assert.True(stopWatch.Elapsed < TimeSpan.FromSeconds(2.0),
                $"Stop took {stopWatch.Elapsed.TotalSeconds:0.0} s while a flush was held.");
            Assert.Equal(0, latest.DroppedFrames);
            Assert.True(result.OutputPaths.Count == 2);
            foreach (string path in result.OutputPaths)
            {
                using var reader = new WavReader(path);
                Assert.InRange(reader.Duration.TotalSeconds, engineSeconds - 0.35, engineSeconds + 0.35);
            }
        }
        finally
        {
            release.Set();
        }
    }

    [Fact]
    public async Task FiveSecondFlush_OnHeldPartFile_WithMp3Output_StopSucceedsAndOutputsHaveFullLength()
    {
        using var folder = new TempFolder("sar-flush-mp3");
        var backend = new FakeAudioCaptureBackend(new FakeBackendOptions(Amplitude: 0.4));
        var release = new ManualResetEventSlim(false);
        var entered = new ManualResetEventSlim(false);
        string? heldPath = null;
        var engine = new RecordingEngine(backend, new AudioConversionService(), flushToDisk: target =>
        {
            if (!target.Path.EndsWith(".part", StringComparison.Ordinal))
                return;
            heldPath = target.Path;
            entered.Set();
            release.Wait(TimeSpan.FromSeconds(5));
        });
        RecordingStatus? latest = null;
        engine.StatusUpdated += s => latest = s;

        try
        {
            await engine.StartAsync(new RecordingRequest(folder.Path, OutputMode.Separate, RecordingFormat.Mp3, 192, 96,
                [
                    new RecordingSourceRequest(RecordingSourceKind.System),
                    new RecordingSourceRequest(RecordingSourceKind.Microphone),
                ]));
            Assert.True(entered.Wait(TimeSpan.FromSeconds(3)), "The first track flush did not start.");
            Assert.NotNull(heldPath);
            Assert.EndsWith(".part", heldPath, StringComparison.Ordinal);
            await WaitUntilAsync(() => latest is { Elapsed.TotalSeconds: >= 2.2 }, 6_000);
            var stopWatch = Stopwatch.StartNew();
            RecordingResult result = await engine.StopAsync();
            stopWatch.Stop();
            double engineSeconds = latest!.Elapsed.TotalSeconds;

            Assert.True(result.Succeeded, result.Message);
            Assert.True(stopWatch.Elapsed < TimeSpan.FromSeconds(2.0),
                $"Stop took {stopWatch.Elapsed.TotalSeconds:0.0} s while a flush was held.");
            Assert.Equal(2, result.OutputPaths.Count);
            foreach (string path in result.OutputPaths)
            {
                Assert.EndsWith(".mp3", path, StringComparison.Ordinal);
                Assert.True(File.Exists(path));
                Assert.InRange(TestAudio.DurationSeconds(path), engineSeconds - 0.35, engineSeconds + 0.35);
            }
        }
        finally
        {
            release.Set();
        }
    }

    [Fact]
    public async Task LateFlushHeld_FinishedFileCanBeDeletedBeforeFlushReleases()
    {
        using var folder = new TempFolder("sar-flush-delete");
        var backend = new FakeAudioCaptureBackend();
        var release = new ManualResetEventSlim(false);
        var entered = new ManualResetEventSlim(false);
        string? heldPath = null;
        var engine = new RecordingEngine(backend, new AudioConversionService(), flushToDisk: target =>
        {
            if (!target.Path.EndsWith(".part", StringComparison.Ordinal))
                return;
            heldPath = target.Path;
            entered.Set();
            release.Wait(TimeSpan.FromSeconds(5));
        });

        try
        {
            await engine.StartAsync(Request(folder.Path,
                new RecordingSourceRequest(RecordingSourceKind.System)));
            Assert.True(entered.Wait(TimeSpan.FromSeconds(3)), "The first track flush did not start.");
            Assert.NotNull(heldPath);
            Assert.EndsWith(".part", heldPath, StringComparison.Ordinal);
            await Task.Delay(1200);
            RecordingResult result = await engine.StopAsync();

            Assert.True(result.Succeeded, result.Message);
            string output = Assert.Single(result.OutputPaths);
            Assert.True(File.Exists(output));
            File.Delete(output);
            Assert.False(File.Exists(output));
        }
        finally
        {
            release.Set();
        }
    }

    [Fact]
    public async Task FlushException_DoesNotEndRecording()
    {
        using var folder = new TempFolder("sar-flush");
        var backend = new FakeAudioCaptureBackend();
        int failures = 0;
        var engine = new RecordingEngine(
            backend,
            new AudioConversionService(),
            firstFlushDelay: TimeSpan.FromMilliseconds(100),
            flushInterval: TimeSpan.FromMilliseconds(200),
            flushToDisk: _ =>
            {
                Interlocked.Increment(ref failures);
                throw new IOException("flush failed");
            });

        await engine.StartAsync(Request(folder.Path,
            new RecordingSourceRequest(RecordingSourceKind.System)));
        await Task.Delay(700);
        Assert.Equal(RecordingState.Recording, engine.State);
        Assert.True(failures > 0);
        RecordingResult result = await engine.StopAsync();
        Assert.True(result.Succeeded, result.Message);
    }

    [Fact]
    public async Task NoFlushStartsAfterStopClosedTheFiles()
    {
        using var folder = new TempFolder("sar-flush");
        var backend = new FakeAudioCaptureBackend();
        var events = new ConcurrentQueue<string>();
        var engine = new RecordingEngine(
            backend,
            new AudioConversionService(),
            firstFlushDelay: TimeSpan.FromMilliseconds(60),
            flushInterval: TimeSpan.FromMilliseconds(80),
            flushToDisk: target => events.Enqueue(target.Path));

        await engine.StartAsync(Request(folder.Path,
            new RecordingSourceRequest(RecordingSourceKind.System)));
        await Task.Delay(450);
        await engine.StopAsync();
        int afterStop = events.Count;
        await Task.Delay(400);
        Assert.Equal(afterStop, events.Count);
    }

    [Fact]
    public async Task PauseFlushesTracksImmediately_ManifestIsNeverAFlushTarget()
    {
        using var folder = new TempFolder("sar-flush");
        var backend = new FakeAudioCaptureBackend();
        var events = new ConcurrentQueue<string>();
        var engine = new RecordingEngine(
            backend,
            new AudioConversionService(),
            firstFlushDelay: TimeSpan.FromSeconds(30),
            flushInterval: TimeSpan.FromSeconds(30),
            flushToDisk: target => events.Enqueue(target.Path));

        await engine.StartAsync(Request(folder.Path,
            new RecordingSourceRequest(RecordingSourceKind.System),
            new RecordingSourceRequest(RecordingSourceKind.Microphone)));
        await Task.Delay(250);
        Assert.Empty(events);

        await engine.PauseAsync();
        await WaitUntilAsync(() => events.Count(p => p.EndsWith(".part", StringComparison.Ordinal)) == 2, 2_000);
        Assert.All(events, p => Assert.EndsWith(".part", p, StringComparison.Ordinal));
        await engine.StopAsync();
    }
}
