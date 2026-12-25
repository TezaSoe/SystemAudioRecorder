using SystemAudioRecorder.App.ViewModels;
using TezaSoe.SystemAudioRecording.Core.Models;
using TezaSoe.SystemAudioRecording.Core.Settings;
using Xunit;

namespace SystemAudioRecorder.App.Tests;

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

    [Fact]
    public async Task ChoiceLists_KeepTheirItems_UnlessTheirSourceChanges()
    {
        await using var h = new VmHarness(settings: new InMemorySettingsService(Settings()));
        MainWindowViewModel vm = h.ViewModel;
        await vm.InitializeAsync();

        FormatChoice[] formats = vm.FormatOptions.ToArray();
        Assert.Equal(3, formats.Length);
        Assert.Empty(vm.BitrateChoices);

        Choice<OutputMode>[] systemModes = vm.OutputModes.ToArray();

        vm.SelectedFormatChoice = formats.Single(c => c.Value == RecordingFormat.Mp3);
        Choice<int>[] mp3Bitrates = vm.BitrateChoices.ToArray();
        Assert.Equal(5, mp3Bitrates.Length);
        vm.SelectedBitrateChoice = mp3Bitrates.Single(c => c.Value == 256);
        for (int i = 0; i < mp3Bitrates.Length; i++)
            Assert.Same(mp3Bitrates[i], vm.BitrateChoices[i]);
        for (int i = 0; i < formats.Length; i++)
            Assert.Same(formats[i], vm.FormatOptions[i]);

        vm.SelectedFormatChoice = formats.Single(c => c.Value == RecordingFormat.Opus);
        Choice<int>[] opusBitrates = vm.BitrateChoices.ToArray();
        Assert.NotSame(mp3Bitrates[0], opusBitrates[0]);
        vm.SelectedBitrateChoice = opusBitrates.Single(c => c.Value == 96);
        for (int i = 0; i < opusBitrates.Length; i++)
            Assert.Same(opusBitrates[i], vm.BitrateChoices[i]);

        vm.SelectedFormatChoice = formats.Single(c => c.Value == RecordingFormat.Wav);
        for (int i = 0; i < opusBitrates.Length; i++)
            Assert.Same(opusBitrates[i], vm.BitrateChoices[i]);
        vm.SelectedFormatChoice = formats.Single(c => c.Value == RecordingFormat.Opus);
        for (int i = 0; i < opusBitrates.Length; i++)
            Assert.Same(opusBitrates[i], vm.BitrateChoices[i]);

        vm.SelectedFormatChoice = formats.Single(c => c.Value == RecordingFormat.Mp3);
        Assert.NotSame(opusBitrates[0], vm.BitrateChoices[0]);

        vm.SelectedOutputModeChoice = vm.OutputModes.Single(c => c.Value == OutputMode.Mixed);
        for (int i = 0; i < systemModes.Length; i++)
            Assert.Same(systemModes[i], vm.OutputModes[i]);

        vm.IsMicrophoneModeSelected = true;
        Choice<OutputMode> micMode = Assert.Single(vm.OutputModes);
        Assert.Equal(OutputMode.Mixed, micMode.Value);

        vm.IsSystemAudioModeSelected = true;
        Assert.Equal(systemModes.Length, vm.OutputModes.Count);
        Assert.NotSame(systemModes[0], vm.OutputModes[0]);

        for (int i = 0; i < formats.Length; i++)
            Assert.Same(formats[i], vm.FormatOptions[i]);
    }
}
