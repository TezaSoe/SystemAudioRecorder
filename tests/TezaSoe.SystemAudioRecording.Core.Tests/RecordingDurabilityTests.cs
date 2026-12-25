using System.Text.Json;
using System.Text.Json.Serialization;
using TezaSoe.SystemAudioRecording.Core.Audio;
using TezaSoe.SystemAudioRecording.Core.Conversion;
using TezaSoe.SystemAudioRecording.Core.Models;
using TezaSoe.SystemAudioRecording.Core.Recovery;
using TezaSoe.SystemAudioRecording.Core.Recording;
using Xunit;

namespace TezaSoe.SystemAudioRecording.Core.Tests;

// These tests wait on flush timing and stop windows and share the engine thread pool
// sizing, so they run serialized with the engine thread pool tests for reliable timing.
[Collection("EngineThreadPool")]
public class RecordingDurabilityTests
{
    private static readonly JsonSerializerOptions ManifestJson = new()
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() },
    };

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
                RecordingManifest manifest = JsonSerializer.Deserialize<RecordingManifest>(
                    File.ReadAllText(source), ManifestJson)!;
                manifest.SaveFolder = copy.Path;
                File.WriteAllText(destination, JsonSerializer.Serialize(manifest, ManifestJson));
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
        string copyRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(copy.Path)) + Path.DirectorySeparatorChar;
        foreach (string path in recovered.Outcome.FinalOutputPaths)
        {
            Assert.StartsWith(copyRoot, Path.GetFullPath(path), StringComparison.Ordinal);
            string key = path.Contains("_microphone", StringComparison.Ordinal) ? "microphone" : "system";
            using var reader = new WavReader(path);
            Assert.Equal(expected[key], reader.FrameCount);
        }
    }

    [Fact]
    public void PendingRecordingStoreSave_LeavesNoTempAndFileCanBeReplacedAndRead()
    {
        using var folder = new TempFolder("sar-manifest");
        var store = new PendingRecordingStore(folder.Path);
        var manifest = new RecordingManifest
        {
            Id = "manifest-replace",
            StartedAt = DateTimeOffset.UtcNow,
            SaveFolder = folder.Path,
            BaseName = "first",
            OutputMode = OutputMode.Separate,
            Format = RecordingFormat.Wav,
        };
        string path = store.Save(manifest);
        Assert.False(File.Exists(path + ".tmp"));
        Assert.Contains("first", File.ReadAllText(path), StringComparison.Ordinal);

        manifest.BaseName = "second";
        store.Save(manifest);
        Assert.False(File.Exists(path + ".tmp"));
        Assert.Contains("second", File.ReadAllText(path), StringComparison.Ordinal);

        using (new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
        }
        string replacement = path + ".replacement";
        File.WriteAllText(replacement, "{\"BaseName\":\"replacement\"}");
        File.Move(replacement, path, overwrite: true);
        Assert.Contains("replacement", File.ReadAllText(path), StringComparison.Ordinal);
        Assert.False(File.Exists(path + ".tmp"));
    }
}
