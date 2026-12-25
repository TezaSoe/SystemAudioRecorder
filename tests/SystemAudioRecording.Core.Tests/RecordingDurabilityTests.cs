using SystemAudioRecording.Core.Audio;
using SystemAudioRecording.Core.Conversion;
using SystemAudioRecording.Core.Models;
using SystemAudioRecording.Core.Recovery;
using SystemAudioRecording.Core.Recording;
using Xunit;

namespace SystemAudioRecording.Core.Tests;

// These tests wait on flush timing and stop windows and share the engine thread pool
// sizing, so they run serialized with the engine thread pool tests for reliable timing.
[Collection("EngineThreadPool")]
public class RecordingDurabilityTests
{
    private static RecordingRequest Request(string folder, params RecordingSourceRequest[] sources) =>
        new(folder, OutputMode.Separate, RecordingFormat.Wav, 192, 96, sources);

    private static string FindPart(string folder, string key) =>
        Directory.GetFiles(folder, $"*.{key}.track.wav.part").Single();

    [Fact]
    public async Task PartFileDuringRecording_HasValidHeaderAndFlushedAudio()
    {
        using var folder = new TempFolder("sar-flush-real");
        var backend = new FakeAudioCaptureBackend();
        var firstFlushed = new ManualResetEventSlim(false);
        var engine = new RecordingEngine(backend, new AudioConversionService(), flushToDisk: target =>
        {
            RandomAccess.FlushToDisk(target.Handle);
            if (target.Path.EndsWith(".part", StringComparison.Ordinal))
                firstFlushed.Set();
        });

        await engine.StartAsync(Request(folder.Path,
            new RecordingSourceRequest(RecordingSourceKind.System)));
        string part = FindPart(folder.Path, "system");
        await Task.Delay(600);
        Assert.True(new FileInfo(part).Length <= WavWriter.HeaderSize,
            $"The part file already contained audio before the first flush: {new FileInfo(part).Length} bytes.");
        Assert.True(firstFlushed.Wait(TimeSpan.FromSeconds(3)), "The first flush did not complete.");

        using var reader = new WavReader(part);
        Assert.Equal(48_000, reader.SampleRate);
        Assert.Equal(2, reader.Channels);
        Assert.True(reader.Duration.TotalSeconds >= 0.75,
            $"Only {reader.Duration.TotalSeconds:0.00} s was visible after the first flush.");
        Assert.True(new FileInfo(part).Length >= WavWriter.HeaderSize + (long)(0.75 * 48_000 * 4));
        await engine.StopAsync();
    }

    [Fact]
    public async Task CopyOfPartFilesAndManifestMidRecording_CanBeRepaired()
    {
        using var folder = new TempFolder("sar-flush-copy");
        using var copy = new TempFolder("sar-flush-copy-repair");
        var backend = new FakeAudioCaptureBackend();
        var flushed = new ManualResetEventSlim(false);
        var engine = new RecordingEngine(backend, new AudioConversionService(), flushToDisk: target =>
        {
            RandomAccess.FlushToDisk(target.Handle);
            if (target.Path.EndsWith(".part", StringComparison.Ordinal))
                flushed.Set();
        });

        await engine.StartAsync(Request(folder.Path,
            new RecordingSourceRequest(RecordingSourceKind.System),
            new RecordingSourceRequest(RecordingSourceKind.Microphone)));
        Assert.True(flushed.Wait(TimeSpan.FromSeconds(3)), "The first flush did not complete.");

        foreach (string source in Directory.GetFiles(folder.Path, "*", SearchOption.AllDirectories))
        {
            string relative = Path.GetRelativePath(folder.Path, source);
            string destination = Path.Combine(copy.Path, relative);
            Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
            if (source.EndsWith(".json", StringComparison.Ordinal))
            {
                string json = File.ReadAllText(source).Replace(folder.Path, copy.Path, StringComparison.Ordinal);
                File.WriteAllText(destination, json);
            }
            else
            {
                using var input = new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                using var output = new FileStream(destination, FileMode.Create, FileAccess.Write, FileShare.None);
                input.CopyTo(output);
            }
        }

        var expected = new Dictionary<string, long>();
        foreach (string part in Directory.GetFiles(copy.Path, "*.part"))
        {
            using var reader = new WavReader(part);
            string key = Path.GetFileName(part).Contains(".microphone.", StringComparison.Ordinal) ? "microphone" : "system";
            expected[key] = reader.FrameCount;
            Assert.True(reader.Duration.TotalSeconds >= 0.75, $"{part}: {reader.Duration.TotalSeconds:0.00} s");
        }
        Assert.Equal(2, expected.Count);
        await engine.StopAsync();

        RecoverySummary summary = await new RecoveryService().RecoverPendingAsync(copy.Path, new AudioConversionService());
        Assert.Empty(summary.Errors);
        RecoveredRecording recovered = Assert.Single(summary.Recovered);
        Assert.Equal(2, recovered.Outcome.FinalOutputPaths.Count);
        foreach (string path in recovered.Outcome.FinalOutputPaths)
        {
            string key = path.Contains("_microphone", StringComparison.Ordinal) ? "microphone" : "system";
            using var reader = new WavReader(path);
            Assert.Equal(expected[key], reader.FrameCount);
        }
    }
}
