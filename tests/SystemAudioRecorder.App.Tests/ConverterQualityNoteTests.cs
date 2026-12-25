using System.IO;
using SystemAudioRecorder.App.Services;
using SystemAudioRecorder.App.ViewModels;
using TezaSoe.SystemAudioRecording.Core.Conversion;
using TezaSoe.SystemAudioRecording.Core.Models;
using Xunit;

namespace SystemAudioRecorder.App.Tests;

public class ConverterQualityNoteTests
{
    private const string WavToWavNote = "Converting MP3 or Opus to WAV does not restore lost quality. The file only gets larger.";
    private const string LossyAgainNote = "Converting a compressed file again lowers the quality a little.";

    private sealed class TempFolder : IDisposable
    {
        public string Path { get; } = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "sar-conv-" + Guid.NewGuid().ToString("N"));

        public TempFolder() => Directory.CreateDirectory(Path);

        public string File(string name)
        {
            string path = System.IO.Path.Combine(Path, name);
            System.IO.File.WriteAllText(path, "audio");
            return path;
        }

        public void Dispose()
        {
            try { Directory.Delete(Path, recursive: true); } catch (IOException) { }
        }
    }

    private static ConverterViewModel CreateConverter(string folder) =>
        new(new FakeConversionService(), new RecordingShell(), new InlineDispatcher(), folder);

    [Fact]
    public void QualityNote_AppearsForPendingCompressedSources_AndFollowsTheTargetFormat()
    {
        using var temp = new TempFolder();
        string wav = temp.File("speech.wav");
        string mp3 = temp.File("music.mp3");
        string opus = temp.File("call.opus");
        ConverterViewModel converter = CreateConverter(temp.Path);
        converter.SelectedTargetFormat = converter.TargetFormatChoices.Single(c => c.Value == RecordingFormat.Opus);

        Assert.False(converter.HasQualityNote);
        Assert.Null(converter.QualityNote);

        converter.AddFiles([wav]);
        Assert.False(converter.HasQualityNote);

        converter.AddFiles([mp3]);
        Assert.True(converter.HasQualityNote);
        Assert.Equal(LossyAgainNote, converter.QualityNote);

        converter.AddFiles([opus]);
        Assert.Equal(LossyAgainNote, converter.QualityNote);

        converter.SelectedTargetFormat = converter.TargetFormatChoices.Single(c => c.Value == RecordingFormat.Mp3);
        Assert.Equal(LossyAgainNote, converter.QualityNote);

        converter.SelectedTargetFormat = converter.TargetFormatChoices.Single(c => c.Value == RecordingFormat.Wav);
        Assert.Equal(WavToWavNote, converter.QualityNote);

        converter.SelectedTargetFormat = converter.TargetFormatChoices.Single(c => c.Value == RecordingFormat.Opus);
        Assert.Equal(LossyAgainNote, converter.QualityNote);
    }

    [Fact]
    public void QualityNote_NoNoteForWavSources_WithCompressedTarget()
    {
        using var temp = new TempFolder();
        ConverterViewModel converter = CreateConverter(temp.Path);
        converter.AddFiles([temp.File("speech.wav")]);

        converter.SelectedTargetFormat = converter.TargetFormatChoices.Single(c => c.Value == RecordingFormat.Mp3);
        Assert.Null(converter.QualityNote);

        converter.SelectedTargetFormat = converter.TargetFormatChoices.Single(c => c.Value == RecordingFormat.Opus);
        Assert.Null(converter.QualityNote);

        converter.SelectedTargetFormat = converter.TargetFormatChoices.Single(c => c.Value == RecordingFormat.Wav);
        Assert.Null(converter.QualityNote);
    }

    [Fact]
    public async Task QualityNote_DisappearsWhenCompressedFilesFinish_AndStaysWhileWavFilesPending()
    {
        using var temp = new TempFolder();
        ConverterViewModel converter = CreateConverter(temp.Path);
        converter.AddFiles([temp.File("speech.wav"), temp.File("music.mp3")]);
        converter.SelectedTargetFormat = converter.TargetFormatChoices.Single(c => c.Value == RecordingFormat.Wav);
        Assert.Equal(WavToWavNote, converter.QualityNote);

        await converter.StartAsync();

        Assert.All(converter.Items, i => Assert.Equal(ConversionItemState.Succeeded, i.State));
        Assert.Null(converter.QualityNote);
        Assert.False(converter.HasQualityNote);
    }

    [Fact]
    public async Task SummaryMessage_ClearedWhenFileAdded_WhenFinishedCleared_AndWhenNewConversionStarts()
    {
        using var temp = new TempFolder();
        string wavA = temp.File("a.wav");
        string wavB = temp.File("b.wav");
        string wavC = temp.File("c.wav");
        ConverterViewModel converter = CreateConverter(temp.Path);

        converter.AddFiles([wavA]);
        await converter.StartAsync();
        Assert.Equal("1 converted.", converter.SummaryMessage);
        Assert.True(converter.HasSummaryMessage);

        converter.AddFiles([wavB]);
        Assert.Null(converter.SummaryMessage);
        Assert.False(converter.HasSummaryMessage);

        await converter.StartAsync();
        Assert.Equal("1 converted.", converter.SummaryMessage);

        converter.ClearCompletedCommand.Execute(null);
        Assert.Null(converter.SummaryMessage);
        Assert.False(converter.HasSummaryMessage);
        Assert.Empty(converter.Items);

        converter.AddFiles([wavC]);
        await converter.StartAsync();
        Assert.Equal("1 converted.", converter.SummaryMessage);

        await converter.StartAsync();
        Assert.Null(converter.SummaryMessage);
        Assert.False(converter.HasSummaryMessage);
    }
}
