using SystemAudioRecording.App.ViewModels;
using SystemAudioRecording.Core.Models;
using SystemAudioRecording.Core.Settings;
using Xunit;

namespace SystemAudioRecording.App.Tests;

public class FormatLabelTests
{
    private static AppSettings Settings() => new()
    {
        ConsentAcknowledged = true,
        Format = RecordingFormat.Wav,
        OutputMode = OutputMode.Separate,
        MicrophoneEnabled = true,
        SpeakerCaptureMode = SpeakerCaptureMode.SystemAudio,
        OpusBitrateKbps = 192,
        Mp3BitrateKbps = 192,
    };

    [Fact]
    public async Task FormatList_UsesChosenBitrate_AndUpdatesImmediately_WithoutLosingFormat()
    {
        await using var h = new VmHarness(settings: new InMemorySettingsService(Settings()));
        MainWindowViewModel vm = h.ViewModel;
        await vm.InitializeAsync();

        vm.SelectedFormatChoice = vm.FormatOptions.Single(c => c.Value == RecordingFormat.Opus);
        Assert.Equal(RecordingFormat.Opus, vm.SelectedFormatChoice?.Value);
        Assert.Equal("Opus — ~86 MB per hour per file at 192 kbps",
            vm.FormatOptions.Single(c => c.Value == RecordingFormat.Opus).Label);

        vm.SelectedBitrateChoice = vm.BitrateChoices.Single(c => c.Value == 256);
        Assert.Equal(RecordingFormat.Opus, vm.SelectedFormatChoice?.Value);
        Assert.Equal(256, vm.SelectedBitrateChoice?.Value);
        Assert.Equal("Opus — ~115 MB per hour per file at 256 kbps",
            vm.FormatOptions.Single(c => c.Value == RecordingFormat.Opus).Label);

        vm.SelectedFormatChoice = vm.FormatOptions.Single(c => c.Value == RecordingFormat.Mp3);
        Assert.Equal("MP3 — ~86 MB per hour per file at 192 kbps",
            vm.FormatOptions.Single(c => c.Value == RecordingFormat.Mp3).Label);

        vm.SelectedBitrateChoice = vm.BitrateChoices.Single(c => c.Value == 128);
        Assert.Equal(RecordingFormat.Mp3, vm.SelectedFormatChoice?.Value);
        Assert.Equal("MP3 — ~58 MB per hour per file at 128 kbps",
            vm.FormatOptions.Single(c => c.Value == RecordingFormat.Mp3).Label);

        vm.SelectedFormatChoice = vm.FormatOptions.Single(c => c.Value == RecordingFormat.Opus);
        Assert.Equal("Opus — ~115 MB per hour per file at 256 kbps",
            vm.FormatOptions.Single(c => c.Value == RecordingFormat.Opus).Label);
    }
}
