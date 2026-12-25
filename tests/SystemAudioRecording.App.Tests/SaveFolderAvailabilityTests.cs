using System.IO;
using SystemAudioRecording.App.ViewModels;
using SystemAudioRecording.Core.Audio;
using SystemAudioRecording.Core.Models;
using SystemAudioRecording.Core.Recovery;
using SystemAudioRecording.Core.Recording;
using Xunit;

namespace SystemAudioRecording.App.Tests;

public class SaveFolderAvailabilityTests
{
    private static async Task<(VmHarness Harness, FakeTimeProvider Time)> CreateAsync()
    {
        var disk = new FakeDiskSpaceProvider { AvailableBytes = 50_000_000_000 };
        var time = new FakeTimeProvider();
        var harness = new VmHarness(
            diskSpace: disk,
            timeProvider: time,
            diskCheckInterval: TimeSpan.FromHours(1));
        harness.ViewModel.SetWindowVisible(true);
        await harness.ViewModel.DiskSpaceRefreshTask;
        return (harness, time);
    }

    [Fact]
    public async Task MissingAtLaunch_ShowsNoticeOnRecordPage_KeepsSavedFolder_AndDoesNotCreateIt()
    {
        (VmHarness h, _) = await CreateAsync();
        await using var guard = h;
        MainWindowViewModel vm = h.ViewModel;
        string folder = h.Folder.Path;
        Directory.Delete(folder, recursive: true);
        vm.SetWindowVisible(false);
        await vm.InitializeAsync();
        vm.SetWindowVisible(true);
        await vm.DiskSpaceRefreshTask;

        Assert.True(vm.ShowSaveFolderMissingNotice);
        Assert.Equal(
            $"The save folder is not available: {folder}. Connect the drive or choose another folder.",
            vm.SaveFolderMissingNoticeText);
        Assert.False(vm.ShowDiskSpaceLine);
        Assert.False(vm.ShowLowDiskSpaceWarning);
        Assert.Null(vm.DiskSpaceText);
        Assert.Equal(folder, vm.SaveFolder);
        Assert.Equal(folder, h.Settings.Load().SaveFolder);
        Assert.False(Directory.Exists(folder));
        Assert.True(vm.ShowChangeSaveFolderAction);
    }

    [Fact]
    public async Task FolderRemovedWhileIdle_ShowsNotice_AndBackAgainShowsFreeSpaceAndStartWorks()
    {
        (VmHarness h, FakeTimeProvider time) = await CreateAsync();
        await using var guard = h;
        MainWindowViewModel vm = h.ViewModel;
        string folder = h.Folder.Path;
        await vm.InitializeAsync();
        Assert.True(vm.ShowDiskSpaceLine);
        Assert.False(vm.ShowSaveFolderMissingNotice);

        Directory.Delete(folder, recursive: true);
        time.Advance(TimeSpan.FromSeconds(5));
        await vm.DiskSpaceRefreshTask;
        Assert.True(vm.ShowSaveFolderMissingNotice);
        Assert.False(vm.ShowDiskSpaceLine);
        Assert.False(vm.ShowLowDiskSpaceWarning);
        Assert.Equal(
            $"The save folder is not available: {folder}. Connect the drive or choose another folder.",
            vm.SaveFolderMissingNoticeText);
        Assert.Equal(folder, h.Settings.Load().SaveFolder);
        Assert.False(Directory.Exists(folder));

        Directory.CreateDirectory(folder);
        time.Advance(TimeSpan.FromSeconds(5));
        await vm.DiskSpaceRefreshTask;
        Assert.False(vm.ShowSaveFolderMissingNotice);
        Assert.Null(vm.SaveFolderMissingNoticeText);
        Assert.True(vm.ShowDiskSpaceLine);
        Assert.Equal("Free on this disk: 50.0 GB, enough for about 36 hours", vm.DiskSpaceText);

        await vm.StartCommand.ExecuteAsync(null);
        await Wait.UntilAsync(() => vm.State == RecordingState.Recording, what: "recording to start after folder returns");
        await vm.StopCommand.ExecuteAsync(null);
        await Wait.UntilAsync(() => !vm.IsActive, what: "recording to stop");
        Assert.NotNull(vm.LastResult);
    }

    [Fact]
    public async Task FolderRemovedAfterCompletedRecording_ShowsFolderNotAvailable()
    {
        (VmHarness h, FakeTimeProvider time) = await CreateAsync();
        await using var guard = h;
        MainWindowViewModel vm = h.ViewModel;
        string folder = h.Folder.Path;
        await vm.InitializeAsync();

        await vm.StartCommand.ExecuteAsync(null);
        await Wait.UntilAsync(() => vm.State == RecordingState.Recording, what: "recording to start");
        await vm.StopCommand.ExecuteAsync(null);
        await Wait.UntilAsync(() => vm.State == RecordingState.Completed, what: "recording to complete");
        Assert.Equal("Saved", vm.StateText);

        Directory.Delete(folder, recursive: true);
        time.Advance(TimeSpan.FromSeconds(5));
        await vm.DiskSpaceRefreshTask;
        Assert.Equal(RecordingState.Completed, vm.State);
        Assert.True(vm.ShowSaveFolderMissingNotice);
        Assert.Equal("Save folder not available", vm.StateText);

        Directory.CreateDirectory(folder);
        time.Advance(TimeSpan.FromSeconds(5));
        await vm.DiskSpaceRefreshTask;
        Assert.Equal("Saved", vm.StateText);
    }

    [Fact]
    public async Task MissingFolder_ChangeFolderCommand_ShowsFreeSpaceForTheNewFolder()
    {
        (VmHarness h, FakeTimeProvider time) = await CreateAsync();
        await using var guard = h;
        MainWindowViewModel vm = h.ViewModel;
        string folder = h.Folder.Path;
        Directory.Delete(folder, recursive: true);
        time.Advance(TimeSpan.FromSeconds(5));
        await vm.DiskSpaceRefreshTask;
        Assert.True(vm.ShowSaveFolderMissingNotice);

        string other = Path.Combine(Path.GetTempPath(), "sar-save-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(other);
        try
        {
            h.Shell.FolderToPick = other;
            await vm.ChooseSaveFolderCommand.ExecuteAsync(null);
            await vm.DiskSpaceRefreshTask;
            Assert.Equal(other, vm.SaveFolder);
            Assert.Equal(other, h.Settings.Load().SaveFolder);
            Assert.False(vm.ShowSaveFolderMissingNotice);
            Assert.Null(vm.SaveFolderMissingNoticeText);
            Assert.True(vm.ShowDiskSpaceLine);
        }
        finally
        {
            Directory.Delete(other, recursive: true);
        }
    }

    [Fact]
    public async Task DriveBack_RefreshesRecordings_AndOffersUnfinishedRecordingsForRepair()
    {
        (VmHarness h, FakeTimeProvider time) = await CreateAsync();
        await using var guard = h;
        MainWindowViewModel vm = h.ViewModel;
        string folder = h.Folder.Path;
        WriteWav(folder, "2026-12-01_10-00-00_system.wav");
        await vm.InitializeAsync();
        Assert.Single(vm.Recordings);

        Directory.Delete(folder, recursive: true);
        time.Advance(TimeSpan.FromSeconds(5));
        await vm.DiskSpaceRefreshTask;
        Assert.True(vm.ShowSaveFolderMissingNotice);
        Assert.False(vm.HasCrashRepairPrompt);

        Directory.CreateDirectory(folder);
        WriteWav(folder, "2026-12-02_10-00-00_system.wav");
        SaveCrashedRecording(folder, "recover-on-return");
        time.Advance(TimeSpan.FromSeconds(5));
        await vm.DiskSpaceRefreshTask;

        Assert.False(vm.ShowSaveFolderMissingNotice);
        Assert.Equal("2026-12-02_10-00-00_system.wav", vm.Recordings.Single().FileName);
        Assert.True(vm.HasCrashRepairPrompt);
        Assert.True(vm.RecoverPendingCommand.CanExecute(null));
    }

    [Fact]
    public async Task DriveRemovedDuringRecording_LeavesRecordingStateWithFolderError_AndOffersRepairWhenBack()
    {
        if (OperatingSystem.IsWindows())
        {
            // Windows refuses to rename a folder while the recording still has files open in it.
            return;
        }

        (VmHarness h, FakeTimeProvider time) = await CreateAsync();
        await using var guard = h;
        MainWindowViewModel vm = h.ViewModel;
        string folder = h.Folder.Path;
        string moved = folder + "-moved";
        await vm.InitializeAsync();
        await vm.StartCommand.ExecuteAsync(null);
        await Wait.UntilAsync(() => vm.State == RecordingState.Recording, what: "recording");
        await Wait.UntilAsync(
            () => Directory.EnumerateFiles(folder).Any(f => new FileInfo(f).Length > 0),
            what: "first audio written to disk");
        string baseName = new PendingRecordingStore(folder).LoadAll().Single().Manifest.BaseName;

        Directory.Move(folder, moved);
        File.WriteAllText(folder, "drive removed");
        await vm.StopCommand.ExecuteAsync(null);
        await Wait.UntilAsync(() => !vm.IsActive, what: "recording to leave active state after drive removal");

        Assert.Equal(
            $"The recording stopped because the save folder is no longer available: {folder}. Connect the drive again to recover what was saved.",
            vm.ErrorMessage);
        Assert.False(vm.ShowSwitchToMicrophoneOffer);
        Assert.False(vm.CanOfferSwitchInErrorBanner);
        Assert.Equal("Stopped with an error", vm.StateText);

        File.Delete(folder);
        Directory.Move(moved, folder);
        time.Advance(TimeSpan.FromSeconds(5));
        await vm.DiskSpaceRefreshTask;
        Assert.False(vm.ShowSaveFolderMissingNotice);
        Assert.False(vm.HasError);
        Assert.Null(vm.ErrorMessage);
        await Wait.UntilAsync(() => vm.HasCrashRepairPrompt, what: "unfinished recording offered for repair after drive returns");

        await vm.RecoverPendingCommand.ExecuteAsync(null);
        await Wait.UntilAsync(() => !vm.HasCrashRepairPrompt, what: "repair to finish");
        string[] repairedNames = vm.Recordings.Select(r => r.FileName).OrderBy(n => n, StringComparer.Ordinal).ToArray();
        Assert.Equal([baseName + "_microphone.wav", baseName + "_system.wav"], repairedNames);
        foreach (string name in repairedNames)
        {
            string repairedPath = Path.Combine(folder, name);
            Assert.True(File.Exists(repairedPath), repairedPath + " is missing");
            Assert.True(new FileInfo(repairedPath).Length > 0, repairedPath + " is empty");
        }
        Assert.False(vm.HasError);
        Assert.Equal("Ready", vm.StateText);
        Assert.True(vm.HasResult);
        Assert.StartsWith($"Recovered 2 files to {folder}:", vm.ResultMessage);
        foreach (string name in repairedNames)
            Assert.Contains(name, vm.ResultMessage);
        Assert.Null(vm.ResilienceMessage);
        vm.OpenSaveFolderCommand.Execute(null);
        Assert.Equal(folder, h.Shell.OpenedFolders.Last());
    }

    [Fact]
    public async Task FolderBack_RemovesOnlyTheMissingFolderError()
    {
        if (OperatingSystem.IsWindows())
        {
            // Windows refuses to rename a folder while the recording still has files open in it.
            return;
        }

        (VmHarness h, FakeTimeProvider time) = await CreateAsync();
        await using var guard = h;
        MainWindowViewModel vm = h.ViewModel;
        string folder = h.Folder.Path;
        string moved = folder + "-moved";
        await vm.InitializeAsync();
        await vm.StartCommand.ExecuteAsync(null);
        await Wait.UntilAsync(() => vm.State == RecordingState.Recording, what: "recording");
        await Wait.UntilAsync(
            () => Directory.EnumerateFiles(folder).Any(f => new FileInfo(f).Length > 0),
            what: "first audio written to disk");

        Directory.Move(folder, moved);
        File.WriteAllText(folder, "drive removed");
        await vm.StopCommand.ExecuteAsync(null);
        await Wait.UntilAsync(() => !vm.IsActive, what: "recording to stop after drive removal");
        Assert.Equal(
            $"The recording stopped because the save folder is no longer available: {folder}. Connect the drive again to recover what was saved.",
            vm.ErrorMessage);

        await vm.StartCommand.ExecuteAsync(null);
        string otherError = $"The save folder does not exist: {folder}. Choose another folder, then press Start again.";
        Assert.Equal(otherError, vm.ErrorMessage);

        File.Delete(folder);
        Directory.Move(moved, folder);
        time.Advance(TimeSpan.FromSeconds(5));
        await vm.DiskSpaceRefreshTask;
        Assert.Equal(otherError, vm.ErrorMessage);
    }

    private static string WriteWav(string folder, string fileName, int seconds = 1, int sampleRate = 48_000, int channels = 1)
    {
        string path = Path.Combine(folder, fileName);
        int dataBytes = sampleRate * channels * 2 * seconds;
        using FileStream stream = File.Create(path);
        using var writer = new BinaryWriter(stream);
        writer.Write("RIFF"u8);
        writer.Write(36 + dataBytes);
        writer.Write("WAVE"u8);
        writer.Write("fmt "u8);
        writer.Write(16);
        writer.Write((short)1);
        writer.Write((short)channels);
        writer.Write(sampleRate);
        writer.Write(sampleRate * channels * 2);
        writer.Write((short)(channels * 2));
        writer.Write((short)16);
        writer.Write("data"u8);
        writer.Write(dataBytes);
        writer.Write(new byte[dataBytes]);
        return path;
    }

    private static void SaveCrashedRecording(string folder, string id)
    {
        string baseName = "2026-12-17_10-00-00_system";
        string tempFile = "." + baseName + ".system.track.wav.part";
        var writer = new WavWriter(Path.Combine(folder, tempFile));
        writer.WriteFrames(new float[24_000 * 2], 24_000);
        writer.DisposeAsync().AsTask().GetAwaiter().GetResult();
        var manifest = new RecordingManifest
        {
            Id = id,
            StartedAt = DateTimeOffset.Now,
            SaveFolder = folder,
            BaseName = baseName,
            OutputMode = OutputMode.Separate,
            Format = RecordingFormat.Wav,
            BitrateKbps = 96,
            Tracks =
            [
                new TrackManifest
                {
                    SourceKey = "system",
                    Kind = RecordingSourceKind.System,
                    DisplayName = "System",
                    TempFileName = tempFile,
                },
            ],
        };
        new PendingRecordingStore(folder).Save(manifest);
    }
}
