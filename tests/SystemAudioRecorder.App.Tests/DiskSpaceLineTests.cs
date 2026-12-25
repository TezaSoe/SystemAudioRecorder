using System.IO;
using SystemAudioRecorder.App.ViewModels;
using TezaSoe.SystemAudioRecording.Core.Audio;
using TezaSoe.SystemAudioRecording.Core.Models;
using TezaSoe.SystemAudioRecording.Core.Recording;
using TezaSoe.SystemAudioRecording.Core.Settings;
using TezaSoe.SystemAudioRecording.Core.Utilities;
using Xunit;

namespace SystemAudioRecorder.App.Tests;

public class DiskSpaceLineTests
{
    private const long StopBytes = 20L * 1024 * 1024;
    private const long WarnBytes = 200L * 1024 * 1024;
    private const long WavTrackBytesPerHour = 691_200_000;

    private static AppSettings Settings(
        RecordingFormat format = RecordingFormat.Wav,
        OutputMode mode = OutputMode.Separate,
        bool microphoneEnabled = false,
        int mp3Bitrate = 192,
        int opusBitrate = 96) => new()
    {
        ConsentAcknowledged = true,
        Format = format,
        OutputMode = mode,
        MicrophoneEnabled = microphoneEnabled,
        SpeakerCaptureMode = SpeakerCaptureMode.SystemAudio,
        Mp3BitrateKbps = mp3Bitrate,
        OpusBitrateKbps = opusBitrate,
    };

    private sealed record Setup(VmHarness Harness, FakeDiskSpaceProvider Disk, FakeTimeProvider Time) : IAsyncDisposable
    {
        public MainWindowViewModel Vm => Harness.ViewModel;

        public async ValueTask DisposeAsync() => await Harness.DisposeAsync();
    }

    private static async Task<Setup> CreateAsync(
        AppSettings? settings = null,
        FakeDiskSpaceProvider? disk = null,
        long engineWarnBytes = WarnBytes)
    {
        disk ??= new FakeDiskSpaceProvider();
        var time = new FakeTimeProvider();
        var harness = new VmHarness(
            settings: new InMemorySettingsService(settings ?? Settings()),
            diskSpace: disk,
            timeProvider: time,
            lowDiskWarnBytes: engineWarnBytes,
            lowDiskStopBytes: StopBytes,
            diskCheckInterval: TimeSpan.FromHours(1));
        harness.ViewModel.SetWindowVisible(true);
        await harness.ViewModel.DiskSpaceRefreshTask;
        return new Setup(harness, disk, time);
    }

    [Fact]
    public async Task FreeSpaceLine_RefreshesEveryFiveSecondsWhileVisible()
    {
        var disk = new FakeDiskSpaceProvider { AvailableBytes = 50_000_000_000 };
        await using Setup s = await CreateAsync(disk: disk);
        MainWindowViewModel vm = s.Vm;

        Assert.True(vm.ShowDiskSpaceLine);
        Assert.False(vm.ShowLowDiskSpaceWarning);
        Assert.Equal("Free on this disk: 50.0 GB, enough for about 72 hours", vm.DiskSpaceText);
        int reads = disk.ReadCount;

        disk.AvailableBytes = 20_000_000_000;
        s.Time.Advance(TimeSpan.FromSeconds(4));
        await vm.DiskSpaceRefreshTask;
        Assert.Equal(reads, disk.ReadCount);

        s.Time.Advance(TimeSpan.FromSeconds(1));
        await vm.DiskSpaceRefreshTask;
        Assert.Equal(reads + 1, disk.ReadCount);
        Assert.Equal("Free on this disk: 20.0 GB, enough for about 28 hours", vm.DiskSpaceText);
    }

    [Fact]
    public async Task FreeSpaceLine_HiddenWindowDoesNoTimerWork_AndShownRefreshesAtOnce()
    {
        var disk = new FakeDiskSpaceProvider { AvailableBytes = 50_000_000_000 };
        await using Setup s = await CreateAsync(disk: disk);
        MainWindowViewModel vm = s.Vm;
        int reads = disk.ReadCount;
        Assert.Equal(1, s.Time.ActiveTimerCount);

        vm.SetWindowVisible(false);
        Assert.Equal(0, s.Time.ActiveTimerCount);
        disk.AvailableBytes = 10_000_000_000;
        s.Time.Advance(TimeSpan.FromSeconds(30));
        await vm.DiskSpaceRefreshTask;
        Assert.Equal(reads, disk.ReadCount);

        vm.SetWindowVisible(true);
        Assert.Equal(1, s.Time.ActiveTimerCount);
        await vm.DiskSpaceRefreshTask;
        Assert.Equal(reads + 1, disk.ReadCount);
        Assert.Equal("Free on this disk: 10.0 GB, enough for about 14 hours", vm.DiskSpaceText);
    }

    [Fact]
    public async Task FreeSpaceLine_SettingsChangesRefreshAtOnce()
    {
        var disk = new FakeDiskSpaceProvider { AvailableBytes = 50_000_000_000 };
        await using Setup s = await CreateAsync(Settings(format: RecordingFormat.Wav, microphoneEnabled: true), disk);
        MainWindowViewModel vm = s.Vm;
        int reads = disk.ReadCount;

        vm.SelectedFormatChoice = vm.FormatOptions.Single(c => c.Value == RecordingFormat.Mp3);
        await vm.DiskSpaceRefreshTask;
        Assert.Equal(reads + 1, disk.ReadCount);
        Assert.Equal("Free on this disk: 50.0 GB, enough for about 32 hours", vm.DiskSpaceText);

        vm.SelectedBitrateChoice = vm.BitrateChoices.Single(c => c.Value == 320);
        await vm.DiskSpaceRefreshTask;
        Assert.Equal(reads + 2, disk.ReadCount);
        Assert.Equal("Free on this disk: 50.0 GB, enough for about 29 hours", vm.DiskSpaceText);

        vm.SelectedOutputModeChoice = vm.OutputModes.Single(c => c.Value == OutputMode.Mixed);
        await vm.DiskSpaceRefreshTask;
        Assert.Equal(reads + 3, disk.ReadCount);
        Assert.Equal("Free on this disk: 50.0 GB, enough for about 22 hours", vm.DiskSpaceText);

        string otherFolder = Path.Combine(Path.GetTempPath(), "sar-other-folder-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(otherFolder);
        try
        {
            s.Harness.Shell.FolderToPick = otherFolder;
            await vm.ChooseSaveFolderCommand.ExecuteAsync(null);
            await vm.DiskSpaceRefreshTask;
            Assert.Equal(reads + 4, disk.ReadCount);
            Assert.Equal(otherFolder, disk.RequestedFolders[^1]);
        }
        finally
        {
            Directory.Delete(otherFolder, recursive: true);
        }
    }

    [Fact]
    public async Task FreeSpaceLine_UnknownSpaceHidesLine()
    {
        var disk = new FakeDiskSpaceProvider { AvailableBytes = long.MaxValue };
        await using Setup s = await CreateAsync(disk: disk);
        MainWindowViewModel vm = s.Vm;

        Assert.False(vm.ShowDiskSpaceLine);
        Assert.False(vm.ShowLowDiskSpaceWarning);
        Assert.Null(vm.DiskSpaceText);
        Assert.Null(vm.LowDiskSpaceText);

        disk.AvailableBytes = 50_000_000_000;
        s.Time.Advance(TimeSpan.FromSeconds(5));
        await vm.DiskSpaceRefreshTask;
        Assert.True(vm.ShowDiskSpaceLine);
        Assert.Contains("50.0 GB", vm.DiskSpaceText, StringComparison.Ordinal);
    }

    [Fact]
    public async Task FreeSpaceLine_LowSpaceShowsWarningBox_AndReturnsToNormalLine()
    {
        var disk = new FakeDiskSpaceProvider { AvailableBytes = 180L * 1024 * 1024 };
        await using Setup s = await CreateAsync(disk: disk);
        MainWindowViewModel vm = s.Vm;

        Assert.Equal(RecordingState.Idle, vm.State);
        Assert.True(vm.IsLowDiskSpace);
        Assert.True(vm.ShowLowDiskSpaceWarning);
        Assert.False(vm.ShowDiskSpaceLine);
        Assert.Equal("Low disk space: 180 MB free. Recording stops automatically at 20 MB.", vm.LowDiskSpaceText);

        disk.AvailableBytes = 50_000_000_000;
        s.Time.Advance(TimeSpan.FromSeconds(5));
        await vm.DiskSpaceRefreshTask;
        Assert.False(vm.IsLowDiskSpace);
        Assert.False(vm.ShowLowDiskSpaceWarning);
        Assert.True(vm.ShowDiskSpaceLine);
        Assert.Equal("Free on this disk: 50.0 GB, enough for about 72 hours", vm.DiskSpaceText);
    }

    [Fact]
    public async Task Estimate_WavSeparateTwoTracks_CountsBothWavTracks()
    {
        var disk = new FakeDiskSpaceProvider { AvailableBytes = 20_000_000_000 + StopBytes };
        await using Setup s = await CreateAsync(
            Settings(format: RecordingFormat.Wav, mode: OutputMode.Separate, microphoneEnabled: true), disk);
        long expectedHours = 20_000_000_000 / (2 * WavTrackBytesPerHour);
        Assert.Equal(14, expectedHours);
        Assert.Equal($"Free on this disk: 20.0 GB, enough for about {expectedHours} hours", s.Vm.DiskSpaceText);
    }

    [Fact]
    public async Task Estimate_Mp3TwoTracks_CountsWavTracksPlusConvertedFiles()
    {
        var disk = new FakeDiskSpaceProvider { AvailableBytes = 20_000_000_000 + StopBytes };
        await using Setup s = await CreateAsync(
            Settings(format: RecordingFormat.Mp3, mode: OutputMode.Separate, microphoneEnabled: true, mp3Bitrate: 192), disk);
        long perHour = 2 * WavTrackBytesPerHour + 2 * FormatInfo.ApproximateBytesPerHour(RecordingFormat.Mp3, 192);
        long expectedHours = 20_000_000_000 / perHour;
        Assert.Equal(12, expectedHours);
        Assert.Equal($"Free on this disk: 20.0 GB, enough for about {expectedHours} hours", s.Vm.DiskSpaceText);
    }

    [Fact]
    public async Task Estimate_Mp3SeparateAndMix_CountsMixedWavAndMixedOutput()
    {
        var disk = new FakeDiskSpaceProvider { AvailableBytes = 20_000_000_000 + StopBytes };
        await using Setup s = await CreateAsync(
            Settings(format: RecordingFormat.Mp3, mode: OutputMode.Both, microphoneEnabled: true, mp3Bitrate: 192), disk);
        long perHour = 3 * WavTrackBytesPerHour + 3 * FormatInfo.ApproximateBytesPerHour(RecordingFormat.Mp3, 192);
        long expectedHours = 20_000_000_000 / perHour;
        Assert.Equal(8, expectedHours);
        Assert.Equal($"Free on this disk: 20.0 GB, enough for about {expectedHours} hours", s.Vm.DiskSpaceText);
    }

    [Fact]
    public async Task Estimate_MinutesBelowOneHour_AndMoreThanHundredHours()
    {
        long thirtyMinutes = WavTrackBytesPerHour / 2;
        var disk = new FakeDiskSpaceProvider { AvailableBytes = StopBytes + thirtyMinutes };
        await using Setup s = await CreateAsync(disk: disk);
        Assert.Equal("Free on this disk: 366 MB, enough for about 30 minutes", s.Vm.DiskSpaceText);

        disk.AvailableBytes = 500_000_000_000;
        s.Time.Advance(TimeSpan.FromSeconds(5));
        await s.Vm.DiskSpaceRefreshTask;
        Assert.Equal("Free on this disk: 500.0 GB, enough for more than 100 hours", s.Vm.DiskSpaceText);
    }

    [Fact]
    public async Task EngineLowDiskWarning_IsNotRepeatedInBannerOnRecordPage()
    {
        var disk = new FakeDiskSpaceProvider { AvailableBytes = 50_000_000_000 };
        await using Setup s = await CreateAsync(disk: disk, engineWarnBytes: 1024);
        MainWindowViewModel vm = s.Vm;
        await vm.StartCommand.ExecuteAsync(null);
        await Wait.UntilAsync(() => vm.State == RecordingState.Recording, what: "recording");
        try
        {
            disk.AvailableBytes = 150L * 1024 * 1024;
            s.Time.Advance(TimeSpan.FromSeconds(5));
            await vm.DiskSpaceRefreshTask;
            Assert.True(vm.ShowLowDiskSpaceWarning);

            FakeAudioSource system = s.Harness.Backend.CreatedSources.Single(src => src.Kind == RecordingSourceKind.System);
            const string warning = "Disk space is low: 150 MB free. The recording will stop safely at 20 MB.";
            vm.SelectedSection = AppSection.Settings;
            system.SimulateFault(FaultKind.DiskSpace, warning, terminal: false);
            await Wait.UntilAsync(
                () => vm.WarningMessage?.Contains(warning, StringComparison.Ordinal) == true,
                what: $"disk warning in banner on another page (warning={vm.WarningMessage}, resilience={vm.ResilienceMessage}, notice={vm.NoticeMessage}, result={vm.ResultMessage}, section={vm.SelectedSection}, state={vm.State}, box={vm.ShowLowDiskSpaceWarning}, error={vm.ErrorMessage})");

            vm.SelectedSection = AppSection.Record;
            Assert.True(vm.ShowLowDiskSpaceWarning);
            Assert.Null(vm.WarningMessage);

            vm.SelectedSection = AppSection.Settings;
            Assert.Contains(warning, vm.WarningMessage, StringComparison.Ordinal);

            vm.SelectedSection = AppSection.Record;
            Assert.Null(vm.WarningMessage);

            vm.SetWindowVisible(false);
            Assert.Contains(warning, vm.WarningMessage, StringComparison.Ordinal);
            vm.SetWindowVisible(true);
            Assert.Null(vm.WarningMessage);
        }
        finally
        {
            await vm.StopCommand.ExecuteAsync(null);
            await Wait.UntilAsync(() => !vm.IsActive, what: "recording to stop");
        }
    }

    private static List<string?> RecordDiskSpaceTexts(MainWindowViewModel vm)
    {
        var seen = new List<string?>();
        vm.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(MainWindowViewModel.DiskSpaceText))
                lock (seen)
                    seen.Add(vm.DiskSpaceText);
        };
        return seen;
    }

    [Fact]
    public async Task SlowDrive_HeldReadIsShownAfterRelease_AndReadsNeverOverlap()
    {
        var disk = new FakeDiskSpaceProvider { AvailableBytes = 50_000_000_000 };
        await using Setup s = await CreateAsync(disk: disk);
        MainWindowViewModel vm = s.Vm;
        List<string?> seen = RecordDiskSpaceTexts(vm);
        using var gate = new ManualResetEventSlim(false);
        disk.Gate = gate;
        disk.AvailableBytes = 20_000_000_000;
        int reads = disk.ReadCount;

        s.Time.Advance(TimeSpan.FromSeconds(5));
        await Wait.UntilAsync(() => disk.ReadCount == reads + 1, what: "held read to start");
        s.Time.Advance(TimeSpan.FromSeconds(5));
        Assert.Equal(reads + 1, disk.ReadCount);

        disk.AvailableBytes = 30_000_000_000;
        gate.Set();
        const string second = "Free on this disk: 30.0 GB, enough for about 43 hours";
        await Wait.UntilAsync(
            () => disk.ReadCount >= reads + 2 && vm.DiskSpaceText == second,
            what: "first value shown and second read finished (text=" + vm.DiskSpaceText + ", reads=" + disk.ReadCount + ")");
        lock (seen)
        {
            Assert.NotEmpty(seen);
            Assert.Equal("Free on this disk: 20.0 GB, enough for about 28 hours", seen[0]);
        }
        Assert.Equal(1, disk.MaxConcurrentReads);
    }

    [Fact]
    public async Task SlowDrive_FolderChangedDuringHeldRead_OldFolderValueIsNeverShown()
    {
        var disk = new FakeDiskSpaceProvider { AvailableBytes = 50_000_000_000 };
        await using Setup s = await CreateAsync(disk: disk);
        MainWindowViewModel vm = s.Vm;
        List<string?> seen = RecordDiskSpaceTexts(vm);
        string otherFolder = Path.Combine(Path.GetTempPath(), "sar-held-read-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(otherFolder);
        try
        {
            using var gate = new ManualResetEventSlim(false);
            disk.Gate = gate;
            disk.AvailableBytes = 10_000_000_000;
            int reads = disk.ReadCount;
            s.Time.Advance(TimeSpan.FromSeconds(5));
            await Wait.UntilAsync(() => disk.ReadCount == reads + 1, what: "held read to start for the old folder");

            s.Harness.Shell.FolderToPick = otherFolder;
            await vm.ChooseSaveFolderCommand.ExecuteAsync(null);
            Assert.Equal(otherFolder, vm.SaveFolder);
            disk.AvailableBytes = 40_000_000_000;
            gate.Set();
            const string expected = "Free on this disk: 40.0 GB, enough for about 57 hours";
            await Wait.UntilAsync(
                () => disk.ReadCount >= reads + 2 && vm.DiskSpaceText == expected,
                what: "new folder value (text=" + vm.DiskSpaceText + ", reads=" + disk.ReadCount + ")");
            Assert.Equal(otherFolder, disk.RequestedFolders[^1]);
            lock (seen)
                Assert.DoesNotContain(seen, t => t is not null && t.StartsWith("Free on this disk: 10.0 GB", StringComparison.Ordinal));
            Assert.Equal(1, disk.MaxConcurrentReads);
        }
        finally
        {
            Directory.Delete(otherFolder, recursive: true);
        }
    }
}
