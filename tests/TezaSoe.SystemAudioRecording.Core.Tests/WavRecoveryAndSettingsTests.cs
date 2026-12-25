using System.Buffers.Binary;
using System.Text;
using TezaSoe.SystemAudioRecording.Core.Audio;
using TezaSoe.SystemAudioRecording.Core.Conversion;
using TezaSoe.SystemAudioRecording.Core.Models;
using TezaSoe.SystemAudioRecording.Core.Recovery;
using TezaSoe.SystemAudioRecording.Core.Recording;
using TezaSoe.SystemAudioRecording.Core.Settings;
using TezaSoe.SystemAudioRecording.Core.Utilities;
using Xunit;

namespace TezaSoe.SystemAudioRecording.Core.Tests;

public class WavAndRecoveryTests
{
    [Fact]
    public async Task WavWriter_WritesStandardHeaderAndRoundTrips()
    {
        using var folder = new TempFolder();
        string path = folder.File("tone.wav");
        float[] samples = TestAudio.Tone(440, 1.0, 0.4);
        var writer = new WavWriter(path);
        writer.WriteFrames(samples, 48_000);
        await writer.FinishAsync();
        await writer.DisposeAsync();

        byte[] header = new byte[80];
        using (FileStream stream = File.OpenRead(path))
            stream.ReadExactly(header);
        Assert.Equal("RIFF", Encoding.ASCII.GetString(header, 0, 4));
        Assert.Equal("WAVE", Encoding.ASCII.GetString(header, 8, 4));
        Assert.Equal("fmt ", Encoding.ASCII.GetString(header, 12, 4));
        Assert.Equal(1, BinaryPrimitives.ReadUInt16LittleEndian(header.AsSpan(20, 2)));
        Assert.Equal(2, BinaryPrimitives.ReadUInt16LittleEndian(header.AsSpan(22, 2)));
        Assert.Equal(48_000u, BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan(24, 4)));
        Assert.Equal(16, BinaryPrimitives.ReadUInt16LittleEndian(header.AsSpan(34, 2)));
        Assert.Equal("data", Encoding.ASCII.GetString(header, 72, 4));
        Assert.Equal(48_000u * 4u, BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan(76, 4)));
        Assert.Equal((uint)(new FileInfo(path).Length - 8), BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan(4, 4)));

        using var reader = new WavReader(path);
        Assert.Equal(48_000, reader.FrameCount);
        Assert.Equal(TimeSpan.FromSeconds(1), reader.Duration);
        float[] decoded = reader.ReadAllForTests();
        Assert.InRange(TestAudio.AmplitudeAt(decoded, 440), 0.39, 0.41);
    }

    [Fact]
    public async Task WavWriter_UpgradesToRf64BeforeFourGigabyteLimit()
    {
        using var folder = new TempFolder();
        string path = folder.File("long.wav");
        // A small threshold exercises the same in-place header upgrade used at 4 GB without writing 4 GB.
        var writer = new WavWriter(path, rf64ThresholdBytes: 20_000);
        float[] samples = TestAudio.Tone(1000, 1.0, 0.3);
        writer.WriteFrames(samples, 48_000);
        await writer.FinishAsync();
        Assert.True(writer.IsRf64);
        await writer.DisposeAsync();

        byte[] header = new byte[80];
        using (FileStream stream = File.OpenRead(path))
            stream.ReadExactly(header);
        Assert.Equal("RF64", Encoding.ASCII.GetString(header, 0, 4));
        Assert.Equal("ds64", Encoding.ASCII.GetString(header, 36, 4));
        Assert.Equal(uint.MaxValue, BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan(76, 4)));
        Assert.Equal(48_000UL * 4UL, BinaryPrimitives.ReadUInt64LittleEndian(header.AsSpan(52, 8)));
        Assert.Equal(48_000UL, BinaryPrimitives.ReadUInt64LittleEndian(header.AsSpan(60, 8)));
        Assert.Equal((ulong)(new FileInfo(path).Length - 8), BinaryPrimitives.ReadUInt64LittleEndian(header.AsSpan(44, 8)));

        using var reader = new WavReader(path);
        Assert.Equal(48_000, reader.FrameCount);
        Assert.InRange(TestAudio.AmplitudeAt(reader.ReadAllForTests(), 1000), 0.29, 0.31);
    }

    [Fact]
    public async Task CrashRepair_TrimsPartialFrameAndFinalizesHeader()
    {
        using var folder = new TempFolder();
        string path = folder.File("crashed.wav.part");
        var writer = new WavWriter(path);
        writer.WriteFrames(TestAudio.Tone(440, 0.5, 0.4), 24_000);
        // Simulate power loss: dispose without FinishAsync, then leave a torn trailing frame.
        await writer.DisposeAsync();
        using (var stream = new FileStream(path, FileMode.Append))
            stream.Write([0x11, 0x22, 0x33]);

        long frames = WavRepair.RepairInPlace(path);

        Assert.Equal(24_000, frames);
        Assert.Equal(80 + 24_000 * 4L, new FileInfo(path).Length);
        byte[] header = new byte[12];
        using (FileStream stream = File.OpenRead(path))
            stream.ReadExactly(header);
        Assert.Equal("RIFF", Encoding.ASCII.GetString(header, 0, 4));
        Assert.Equal((uint)(new FileInfo(path).Length - 8), BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan(4, 4)));
        using var reader = new WavReader(path);
        Assert.Equal(24_000, reader.FrameCount);
    }

    [Fact]
    public async Task Recovery_RepairsUnfinishedTrackAndOffersConversion()
    {
        using var folder = new TempFolder();
        string baseName = "2026-12-17_10-00-00_system";
        string tempFile = "." + baseName + ".system.track.wav.part";
        var writer = new WavWriter(folder.File(tempFile));
        writer.WriteFrames(TestAudio.Tone(440, 0.75, 0.4), 36_000);
        await writer.DisposeAsync(); // crash: header not finalized

        var manifest = new RecordingManifest
        {
            Id = "recover-me",
            StartedAt = DateTimeOffset.Now,
            SaveFolder = folder.Path,
            BaseName = baseName,
            OutputMode = OutputMode.Separate,
            Format = RecordingFormat.Opus,
            BitrateKbps = 96,
            Tracks = [new TrackManifest { SourceKey = "system", Kind = RecordingSourceKind.System, DisplayName = "System", TempFileName = tempFile }],
        };
        var store = new PendingRecordingStore(folder.Path);
        store.Save(manifest);

        var summary = await new RecoveryService().RecoverPendingAsync(folder.Path, new AudioConversionService());

        Assert.Empty(summary.Errors);
        RecoveredRecording recovered = Assert.Single(summary.Recovered);
        Assert.True(recovered.Outcome.NeedsConversion);
        Assert.Equal(RecordingFormat.Opus, recovered.OriginalFormat);
        string wav = Assert.Single(recovered.Outcome.WavOutputPaths);
        Assert.True(File.Exists(wav));
        Assert.False(File.Exists(folder.File(tempFile)));
        Assert.Equal(36_000, new WavReader(wav).FrameCount);
        Assert.Empty(store.LoadAll());
    }

    [Fact]
    public void PendingStore_IgnoresMalformedManifestWithoutDeletingIt()
    {
        using var folder = new TempFolder();
        var store = new PendingRecordingStore(folder.Path);
        Directory.CreateDirectory(store.Folder);
        string bad = Path.Combine(store.Folder, "bad.json");
        File.WriteAllText(bad, "{not json");
        Assert.Empty(store.LoadAll());
        Assert.True(File.Exists(bad));
    }
}

public class SettingsAndNamingTests
{
    [Fact]
    public void Settings_DefaultsAreDownloadsAndWav()
    {
        var settings = new AppSettings().Normalize();
        Assert.Equal(RecordingFormat.Wav, settings.Format);
        Assert.Equal(192, settings.Mp3BitrateKbps);
        Assert.Equal(OutputMode.Separate, settings.OutputMode);
        Assert.True(settings.MicrophoneEnabled);
        Assert.False(settings.ConsentAcknowledged);
        Assert.Null(settings.SaveFolder);
        string downloads = KnownFolders.GetDownloadsFolder();
        Assert.False(string.IsNullOrWhiteSpace(downloads));
        Assert.Equal(downloads, settings.GetEffectiveSaveFolder());
    }

    [Fact]
    public void Settings_RoundTripPersistenceAndMalformedFallback()
    {
        using var folder = new TempFolder();
        string path = folder.File("config/settings.json");
        var store = new SettingsStore(path);
        AppSettings loaded = store.Load();
        Assert.Equal(RecordingFormat.Wav, loaded.Format);

        loaded.SaveFolder = folder.Path;
        loaded.Format = RecordingFormat.Mp3;
        loaded.Mp3BitrateKbps = 256;
        loaded.OutputMode = OutputMode.Both;
        loaded.DefaultScope = CaptureScope.Application;
        loaded.DefaultApplicationId = "zoom";
        loaded.DefaultMicrophoneId = "mic-1";
        loaded.MicrophoneEnabled = false;
        loaded.ConsentAcknowledged = true;
        store.Save(loaded);

        AppSettings again = new SettingsStore(path).Load();
        Assert.Equal(folder.Path, again.SaveFolder);
        Assert.Equal(RecordingFormat.Mp3, again.Format);
        Assert.Equal(256, again.Mp3BitrateKbps);
        Assert.Equal(OutputMode.Both, again.OutputMode);
        Assert.Equal(CaptureScope.Application, again.DefaultScope);
        Assert.Equal("zoom", again.DefaultApplicationId);
        Assert.Equal("mic-1", again.DefaultMicrophoneId);
        Assert.False(again.MicrophoneEnabled);
        Assert.True(again.ConsentAcknowledged);

        File.WriteAllText(path, "corrupt");
        Assert.Equal(RecordingFormat.Wav, store.Load().Format);
    }

    [Fact]
    public void KnownFolders_UsesXdgDownloadDirAndFallsBackToHomeDownloads()
    {
        using var folder = new TempFolder();
        string config = Path.Combine(folder.Path, ".config");
        Directory.CreateDirectory(config);
        File.WriteAllText(Path.Combine(config, "user-dirs.dirs"), "# comment\nXDG_DESKTOP_DIR=\"$HOME/Desktop\"\nXDG_DOWNLOAD_DIR=\"$HOME/My Downloads\"\n");
        Assert.Equal(Path.Combine(folder.Path, "My Downloads"), KnownFolders.ResolveLinuxDownloads(folder.Path, null));
        Assert.Equal(Path.Combine(folder.Path, "My Downloads"), KnownFolders.ResolveLinuxDownloads(folder.Path, config));
        File.WriteAllText(Path.Combine(config, "user-dirs.dirs"), "XDG_DOWNLOAD_DIR=\"$HOME/Inline\"\n");
        Assert.Equal(Path.Combine(folder.Path, "Inline"), KnownFolders.ResolveLinuxDownloads(folder.Path, config));
        File.Delete(Path.Combine(config, "user-dirs.dirs"));
        Assert.Equal(Path.Combine(folder.Path, "Downloads"), KnownFolders.ResolveLinuxDownloads(folder.Path, config));
    }

    [Fact]
    public void FileNames_DefaultPatternSanitizesAndNeverOverwrites()
    {
        DateTimeOffset when = new(2026, 12, 17, 9, 5, 7, TimeSpan.Zero);
        Assert.Equal("2026-12-17_09-05-07_system", FileNames.BuildBaseName(when, "system"));
        Assert.Equal("2026-12-17_09-05-07_zoom-workplace", FileNames.BuildBaseName(when, "Zoom Workplace"));
        Assert.Equal("2026-12-17_09-05-07_line", FileNames.BuildBaseName(when, "  LINE  "));

        using var folder = new TempFolder();
        File.WriteAllBytes(folder.File("2026-12-17_09-05-07_system.wav"), [1]);
        string unique = FileNames.GetUniquePath(folder.Path, "2026-12-17_09-05-07_system", ".wav");
        Assert.Equal(folder.File("2026-12-17_09-05-07_system_2.wav"), unique);
        Assert.True(FileNames.IsValidFileName("recording_2.wav"));
        Assert.False(FileNames.IsValidFileName("../escape.wav"));
        Assert.False(FileNames.IsValidFileName("sub/dir.wav"));
    }

    [Fact]
    public void FormatInfo_ReasonableHourlySizes()
    {
        Assert.Equal(691_200_000L, FormatInfo.ApproximateBytesPerHour(RecordingFormat.Wav, 192));
        Assert.Equal(86_400_000L, FormatInfo.ApproximateBytesPerHour(RecordingFormat.Mp3, 192));
        Assert.Equal(43_200_000L, FormatInfo.ApproximateBytesPerHour(RecordingFormat.Opus, 96));
        Assert.Equal(".mp3", FormatInfo.Extension(RecordingFormat.Mp3));
        Assert.Equal(".opus", FormatInfo.Extension(RecordingFormat.Opus));
    }

    [Fact]
    public void StateMachine_EnforcesValidTransitions()
    {
        var machine = new RecordingStateMachine();
        Assert.Equal(RecordingState.Idle, machine.State);
        Assert.False(machine.TryTransition(RecordingState.Paused, out _));
        machine.Transition(RecordingState.Starting);
        machine.Transition(RecordingState.Recording);
        machine.Transition(RecordingState.Paused);
        machine.Transition(RecordingState.Recording);
        machine.Transition(RecordingState.Stopping);
        machine.Transition(RecordingState.Converting);
        machine.Transition(RecordingState.Completed);
        Assert.Throws<InvalidOperationException>(() => machine.Transition(RecordingState.Paused));
        machine.Transition(RecordingState.Idle);
    }
}
