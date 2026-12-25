using System.Collections.Concurrent;
using System.Diagnostics;
using SystemAudioRecording.Core.Audio;
using SystemAudioRecording.Core.Conversion;
using SystemAudioRecording.Core.Models;
using SystemAudioRecording.Core.Recording;
using Xunit;

namespace SystemAudioRecording.Core.Tests;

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
        int flushCalls = 0;
        var engine = new RecordingEngine(backend, new AudioConversionService(), flushToDisk: _ =>
        {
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
            Assert.True(entered.Wait(TimeSpan.FromSeconds(3)), "The first flush did not start.");
            await WaitUntilAsync(() => latest is { Elapsed.TotalSeconds: >= 2.2 }, 6_000);
            double engineSeconds = latest!.Elapsed.TotalSeconds;
            var stopWatch = Stopwatch.StartNew();
            RecordingResult result = await engine.StopAsync();
            stopWatch.Stop();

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
    public async Task PauseFlushesImmediately_AndManifestFlushesOnce()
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
        await WaitUntilAsync(() => events.Any(p => p.EndsWith(".json", StringComparison.Ordinal)), 2_000);
        Assert.Single(events.Where(p => p.EndsWith(".json", StringComparison.Ordinal)));
        await Task.Delay(250);
        Assert.Empty(events.Where(p => p.EndsWith(".part", StringComparison.Ordinal)));

        await engine.PauseAsync();
        await WaitUntilAsync(() => events.Count(p => p.EndsWith(".part", StringComparison.Ordinal)) == 2, 2_000);
        await engine.StopAsync();
    }
}
