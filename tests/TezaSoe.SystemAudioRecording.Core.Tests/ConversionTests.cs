using TezaSoe.SystemAudioRecording.Core.Conversion;
using TezaSoe.SystemAudioRecording.Core.Models;
using Xunit;

namespace TezaSoe.SystemAudioRecording.Core.Tests;

public class ConversionTests
{
    [Fact]
    public async Task EveryFormatPair_DecodesWithMatchingDurationAndTone()
    {
        using var folder = new TempFolder();
        var service = new AudioConversionService();
        string outputDir = folder.File("out");
        Directory.CreateDirectory(outputDir);
        string wavInput = TestAudio.WriteWav(folder.File("input.wav"), 440, 1.5, 0.4);

        var inputs = new (RecordingFormat Format, string Path)[3];
        inputs[0] = (RecordingFormat.Wav, wavInput);
        foreach ((RecordingFormat format, int bitrate) in new[] { (RecordingFormat.Mp3, 192), (RecordingFormat.Opus, 96) })
        {
            ConversionResult created = await service.ConvertAsync(new ConversionRequest(wavInput, outputDir, format, bitrate));
            Assert.True(created.Succeeded, created.Error);
            inputs[(int)format] = (format, created.OutputPath!);
        }

        foreach (var (inputFormat, inputPath) in inputs)
        {
            foreach ((RecordingFormat target, int bitrate) in new[] { (RecordingFormat.Wav, 0), (RecordingFormat.Mp3, 192), (RecordingFormat.Opus, 96) })
            {
                ConversionResult result = await service.ConvertAsync(new ConversionRequest(inputPath, outputDir, target, bitrate));
                Assert.True(result.Succeeded, $"{inputFormat} -> {target}: {result.Error}");
                Assert.NotNull(result.OutputPath);
                Assert.True(File.Exists(result.OutputPath));
                Assert.True(File.Exists(inputPath), "Original must be kept by default");
                Assert.EndsWith(FormatInfoExtension(target), result.OutputPath);

                double duration = TestAudio.DurationSeconds(result.OutputPath!);
                Assert.InRange(duration, 1.5 - 0.3, 1.5 + 0.3);
                float[] decoded = TestAudio.ReadAll(result.OutputPath!);
                Assert.InRange(TestAudio.AmplitudeAt(decoded, 440), 0.28, 0.5);
                Assert.True(TestAudio.AmplitudeAt(decoded, 1000) < 0.05, $"{inputFormat} -> {target} had unexpected 1 kHz energy.");
            }
        }

        Assert.Empty(Directory.GetFiles(outputDir, "*.converting"));
    }

    private static string FormatInfoExtension(RecordingFormat format) => format switch
    {
        RecordingFormat.Wav => ".wav",
        RecordingFormat.Mp3 => ".mp3",
        RecordingFormat.Opus => ".opus",
        _ => throw new ArgumentOutOfRangeException(nameof(format)),
    };

    [Fact]
    public async Task Batch_OneCorruptFileDoesNotStopTheRest_AndNoPartialFileIsLeft()
    {
        using var folder = new TempFolder();
        var service = new AudioConversionService();
        string outputDir = folder.File("out");
        Directory.CreateDirectory(outputDir);
        string first = TestAudio.WriteWav(folder.File("first.wav"), 440, 0.6, 0.4);
        string corrupt = folder.File("broken.mp3");
        await File.WriteAllBytesAsync(corrupt, [0x01, 0x02, 0x03, 0x04, 0x05, 0x06, 0x07, 0x08, 0x09]);
        string second = TestAudio.WriteWav(folder.File("second.wav"), 1000, 0.6, 0.4);
        var completed = new List<int>();

        BatchConversionOutcome outcome = await ConversionBatch.RunAsync(service,
            [
                new ConversionRequest(first, outputDir, RecordingFormat.Mp3, 192),
                new ConversionRequest(corrupt, outputDir, RecordingFormat.Mp3, 192),
                new ConversionRequest(second, outputDir, RecordingFormat.Opus, 96),
            ],
            (index, _) => completed.Add(index));

        Assert.Equal([0, 1, 2], completed);
        Assert.Equal(2, outcome.Succeeded);
        Assert.Equal(1, outcome.Failed);
        Assert.Equal(0, outcome.Cancelled);
        Assert.False(outcome.Results[1].Succeeded);
        Assert.False(outcome.Results[1].Cancelled);
        Assert.NotNull(outcome.Results[1].Error);
        Assert.True(File.Exists(corrupt), "Failed conversion must keep the original");
        Assert.True(File.Exists(outcome.Results[0].OutputPath!));
        Assert.True(File.Exists(outcome.Results[2].OutputPath!));
        Assert.Empty(Directory.GetFiles(outputDir, "*.converting"));
        Assert.Equal(2, Directory.GetFiles(outputDir).Length);
        Assert.True(TestAudio.AmplitudeAt(TestAudio.ReadAll(outcome.Results[2].OutputPath!), 1000) > 0.28);
    }

    [Fact]
    public async Task Cancel_ReturnsCancelledAndLeavesNoOutputOrPartialFile()
    {
        using var folder = new TempFolder();
        string outputDir = folder.File("out");
        Directory.CreateDirectory(outputDir);
        string source = TestAudio.WriteWav(folder.File("long.wav"), 440, 4.0, 0.4);
        var service = new AudioConversionService();
        using var cancellation = new CancellationTokenSource();
        int reports = 0;
        var progress = new SynchronousProgress<double>(fraction =>
        {
            reports++;
            if (fraction < 0.9)
                cancellation.Cancel();
        });

        ConversionResult result = await service.ConvertAsync(new ConversionRequest(source, outputDir, RecordingFormat.Mp3, 192), progress, cancellation.Token);

        Assert.False(result.Succeeded);
        Assert.True(result.Cancelled);
        Assert.Null(result.OutputPath);
        Assert.True(reports >= 1);
        Assert.True(File.Exists(source));
        Assert.Empty(Directory.GetFiles(outputDir));
    }

    [Fact]
    public async Task Collisions_GetUniqueNames_AndOriginalIsDeletedOnlyWhenRequestedAfterVerification()
    {
        using var folder = new TempFolder();
        string outputDir = folder.File("out");
        Directory.CreateDirectory(outputDir);
        var service = new AudioConversionService();
        string source = TestAudio.WriteWav(folder.File("meeting.wav"), 440, 0.8, 0.4);

        ConversionResult first = await service.ConvertAsync(new ConversionRequest(source, outputDir, RecordingFormat.Mp3, 192));
        ConversionResult second = await service.ConvertAsync(new ConversionRequest(source, outputDir, RecordingFormat.Mp3, 192));
        Assert.True(first.Succeeded, first.Error);
        Assert.True(second.Succeeded, second.Error);
        Assert.Equal("meeting.mp3", Path.GetFileName(first.OutputPath));
        Assert.Equal("meeting_2.mp3", Path.GetFileName(second.OutputPath));
        Assert.True(File.Exists(source));
        Assert.True(TestAudio.AmplitudeAt(TestAudio.ReadAll(first.OutputPath!), 440) > 0.3);

        // A pre-existing file that is not ours must never be overwritten.
        File.WriteAllText(Path.Combine(outputDir, "meeting_3.mp3"), "keep");
        ConversionResult third = await service.ConvertAsync(new ConversionRequest(source, outputDir, RecordingFormat.Mp3, 192, DeleteOriginalAfterSuccess: true));
        Assert.True(third.Succeeded, third.Error);
        Assert.Equal("meeting_4.mp3", Path.GetFileName(third.OutputPath));
        Assert.Equal("keep", File.ReadAllText(Path.Combine(outputDir, "meeting_3.mp3")));
        Assert.True(third.OriginalDeleted);
        Assert.False(File.Exists(source));
        Assert.True(File.Exists(third.OutputPath));
    }

    [Fact]
    public async Task OutputBaseName_IsUsedAndMissingOutputFolderFailsWithoutCreatingFiles()
    {
        using var folder = new TempFolder();
        string outputDir = folder.File("out");
        Directory.CreateDirectory(outputDir);
        string source = TestAudio.WriteWav(folder.File("raw.wav"), 440, 0.6, 0.4);
        var service = new AudioConversionService();

        ConversionResult named = await service.ConvertAsync(new ConversionRequest(source, outputDir, RecordingFormat.Wav, 0, OutputBaseName: "Custom Name"));
        Assert.True(named.Succeeded, named.Error);
        Assert.Equal("Custom Name.wav", Path.GetFileName(named.OutputPath));

        ConversionResult missing = await service.ConvertAsync(new ConversionRequest(source, folder.File("missing"), RecordingFormat.Mp3, 192));
        Assert.False(missing.Succeeded);
        Assert.Contains("output folder", missing.Error, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Mp3Bitrate_AffectsEncodedOutputSize()
    {
        using var folder = new TempFolder();
        string outputDir = folder.File("out");
        Directory.CreateDirectory(outputDir);
        string source = TestAudio.WriteWav(folder.File("tone.wav"), 440, 2.0, 0.4);
        var service = new AudioConversionService();

        ConversionResult low = await service.ConvertAsync(new ConversionRequest(source, outputDir, RecordingFormat.Mp3, 64, OutputBaseName: "low"));
        ConversionResult high = await service.ConvertAsync(new ConversionRequest(source, outputDir, RecordingFormat.Mp3, 256, OutputBaseName: "high"));
        Assert.True(low.Succeeded, low.Error);
        Assert.True(high.Succeeded, high.Error);
        double ratio = new FileInfo(high.OutputPath!).Length / (double)new FileInfo(low.OutputPath!).Length;
        Assert.InRange(ratio, 2.5, 5.5);
        Assert.InRange(TestAudio.DurationSeconds(high.OutputPath!), 2.0 - 0.25, 2.0 + 0.25);
    }

    [Fact]
    public async Task ConversionQueue_RunsAllItemsIncludingOneFailure()
    {
        using var folder = new TempFolder();
        string outputDir = folder.File("out");
        Directory.CreateDirectory(outputDir);
        string good = TestAudio.WriteWav(folder.File("good.wav"), 440, 0.5, 0.4);
        string bad = folder.File("bad.wav");
        await File.WriteAllTextAsync(bad, "not a wav");
        await using var queue = new ConversionQueueService(new AudioConversionService());

        Task<ConversionResult> badTask = queue.EnqueueAsync(new ConversionRequest(bad, outputDir, RecordingFormat.Mp3, 192));
        Task<ConversionResult> goodTask = queue.EnqueueAsync(new ConversionRequest(good, outputDir, RecordingFormat.Mp3, 192));
        ConversionResult[] results = await Task.WhenAll(badTask, goodTask).WaitAsync(TimeSpan.FromSeconds(30));

        Assert.False(results[0].Succeeded);
        Assert.True(results[1].Succeeded, results[1].Error);
        Assert.True(File.Exists(results[1].OutputPath));
    }
}
