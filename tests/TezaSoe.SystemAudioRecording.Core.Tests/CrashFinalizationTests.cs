using TezaSoe.SystemAudioRecording.Core.Audio;
using TezaSoe.SystemAudioRecording.Core.Conversion;
using TezaSoe.SystemAudioRecording.Core.Models;
using TezaSoe.SystemAudioRecording.Core.Recovery;
using Xunit;

namespace TezaSoe.SystemAudioRecording.Core.Tests;

public class CrashFinalizationTests
{
    private enum CrashStage
    {
        BeforeRename,
        BetweenRenames,
        AfterRenames,
    }

    private const int SystemFrames = 4800;
    private const int MicFrames = 3600;
    private const int MixedFrames = SystemFrames;

    private static void WriteWav(string path, int frames, float frequency = 440)
    {
        var writer = new WavWriter(path);
        writer.WriteFrames(TestAudio.Tone(frequency, frames / 48000.0, 0.3f), frames);
        writer.FinishAsync().GetAwaiter().GetResult();
        writer.DisposeAsync().AsTask().GetAwaiter().GetResult();
    }

    private static string TempName(string baseName, string key) => $".{baseName}.{key}.track.wav.part";

    private static RecordingManifest CreateManifest(
        string folder,
        OutputMode mode,
        RecordingFormat format,
        string baseName,
        bool withPlannedPaths)
    {
        var manifest = new RecordingManifest
        {
            Id = "crash-" + Guid.NewGuid().ToString("N"),
            StartedAt = DateTimeOffset.Now,
            SaveFolder = folder,
            BaseName = baseName,
            OutputMode = mode,
            Format = format,
            BitrateKbps = format == RecordingFormat.Mp3 ? 192 : 96,
            Tracks =
            [
                new TrackManifest
                {
                    SourceKey = "system",
                    Kind = RecordingSourceKind.System,
                    DisplayName = "System",
                    TempFileName = TempName(baseName, "system"),
                },
                new TrackManifest
                {
                    SourceKey = "microphone",
                    Kind = RecordingSourceKind.Microphone,
                    DisplayName = "Microphone",
                    TempFileName = TempName(baseName, "microphone"),
                },
            ],
        };
        if (withPlannedPaths)
        {
            if (mode is OutputMode.Separate or OutputMode.Both)
            {
                manifest.Tracks[0].FinalPath = Path.Combine(folder, $"{baseName}_system.wav");
                manifest.Tracks[1].FinalPath = Path.Combine(folder, $"{baseName}_microphone.wav");
            }
            if (mode is OutputMode.Mixed or OutputMode.Both)
                manifest.MixedFinalPath = Path.Combine(folder, $"{baseName}_mixed.wav");
        }
        return manifest;
    }

    private static void ArrangeCrashState(string folder, RecordingManifest manifest, CrashStage stage)
    {
        string baseName = manifest.BaseName;
        bool separate = manifest.OutputMode is OutputMode.Separate or OutputMode.Both;
        bool mixed = manifest.OutputMode is OutputMode.Mixed or OutputMode.Both;
        string sysTemp = Path.Combine(folder, TempName(baseName, "system"));
        string micTemp = Path.Combine(folder, TempName(baseName, "microphone"));
        string sysFinal = Path.Combine(folder, $"{baseName}_system.wav");
        string micFinal = Path.Combine(folder, $"{baseName}_microphone.wav");
        string mixedFinal = Path.Combine(folder, $"{baseName}_mixed.wav");

        if (stage == CrashStage.BeforeRename)
        {
            WriteWav(sysTemp, SystemFrames, 440);
            WriteWav(micTemp, MicFrames, 880);
            return;
        }

        if (stage == CrashStage.BetweenRenames)
        {
            if (separate)
            {
                WriteWav(sysFinal, SystemFrames, 440);
                WriteWav(micTemp, MicFrames, 880);
            }
            if (mixed)
                WriteWav(mixedFinal, MixedFrames, 660);
            if (manifest.OutputMode == OutputMode.Mixed)
            {
                WriteWav(sysTemp, SystemFrames, 440);
                WriteWav(micTemp, MicFrames, 880);
            }
            return;
        }

        // AfterRenames
        if (separate)
        {
            WriteWav(sysFinal, SystemFrames, 440);
            WriteWav(micFinal, MicFrames, 880);
        }
        if (mixed)
            WriteWav(mixedFinal, MixedFrames, 660);
    }

    [Theory]
    [InlineData(OutputMode.Separate, RecordingFormat.Wav)]
    [InlineData(OutputMode.Mixed, RecordingFormat.Wav)]
    [InlineData(OutputMode.Both, RecordingFormat.Wav)]
    [InlineData(OutputMode.Separate, RecordingFormat.Mp3)]
    [InlineData(OutputMode.Mixed, RecordingFormat.Mp3)]
    [InlineData(OutputMode.Both, RecordingFormat.Mp3)]
    public async Task Crash_during_finalization_is_repaired_before_between_and_after_renames(
        OutputMode mode,
        RecordingFormat format)
    {
        foreach (CrashStage stage in Enum.GetValues<CrashStage>())
        {
            using var folder = new TempFolder();
            string baseName = "2026-12-22_10-00-00_all";
            RecordingManifest manifest = CreateManifest(folder.Path, mode, format, baseName, withPlannedPaths: true);
            ArrangeCrashState(folder.Path, manifest, stage);
            var store = new PendingRecordingStore(folder.Path);
            store.Save(manifest);

            RecoverySummary summary = await new RecoveryService().RecoverPendingAsync(folder.Path, new AudioConversionService());

            Assert.True(summary.Errors.Count == 0, $"{mode}/{format}/{stage}: {string.Join("; ", summary.Errors)}");
            RecoveredRecording recovered = Assert.Single(summary.Recovered);
            Assert.Empty(store.LoadAll());
            Assert.Empty(Directory.GetFiles(folder.Path, "*.part"));

            int expectedOutputs = mode switch
            {
                OutputMode.Separate => 2,
                OutputMode.Mixed => 1,
                OutputMode.Both => 3,
                _ => throw new InvalidOperationException(),
            };
            if (format == RecordingFormat.Wav)
            {
                Assert.Equal(expectedOutputs, recovered.Outcome.FinalOutputPaths.Count);
                Assert.All(recovered.Outcome.FinalOutputPaths, p => Assert.True(File.Exists(p), $"{mode}/{stage}: missing {p}"));
                Assert.Empty(Directory.GetFiles(folder.Path, "*_2.*"));
                Assert.DoesNotContain(recovered.Outcome.FinalOutputPaths, p => p.EndsWith(".mp3", StringComparison.Ordinal));

                if (mode is OutputMode.Separate or OutputMode.Both)
                {
                    Assert.Equal(SystemFrames, new WavReader(Path.Combine(folder.Path, baseName + "_system.wav")).FrameCount);
                    Assert.Equal(MicFrames, new WavReader(Path.Combine(folder.Path, baseName + "_microphone.wav")).FrameCount);
                }
                if (mode is OutputMode.Mixed or OutputMode.Both)
                {
                    // An existing mixed file must be registered (not mixed again from the tracks); a fresh
                    // mix in the before-rename stage has exactly the longest track's frame count.
                    Assert.Equal(MixedFrames, new WavReader(Path.Combine(folder.Path, baseName + "_mixed.wav")).FrameCount);
                }
            }
            else
            {
                Assert.Equal(expectedOutputs, recovered.Outcome.FinalOutputPaths.Count);
                Assert.All(recovered.Outcome.FinalOutputPaths, p =>
                {
                    Assert.True(File.Exists(p), $"{mode}/{stage}: missing {p}");
                    Assert.EndsWith(".mp3", p);
                });
                Assert.False(recovered.Outcome.NeedsConversion, $"{mode}/{stage}: conversion should be finished");
                Assert.False(Directory.Exists(folder.Path) && Directory.GetFiles(folder.Path, "*.wav").Length > 0,
                    $"{mode}/{stage}: converted WAV should not remain");
                Assert.Empty(Directory.GetFiles(folder.Path, "*_2.*"));
            }
        }
    }

    [Fact]
    public async Task Legacy_manifest_without_planned_paths_finds_separate_single_and_mixed_final_names()
    {
        string[] baseNames = ["2026-12-22_10-00-00_sep", "2026-12-22_10-00-00_single", "2026-12-22_10-00-00_mixed", "2026-12-22_10-00-00_both"];
        foreach (string baseName in baseNames)
        {
            using var folder = new TempFolder();
            if (baseName.EndsWith("_sep", StringComparison.Ordinal))
            {
                WriteWav(Path.Combine(folder.Path, baseName + "_system.wav"), SystemFrames);
                WriteWav(Path.Combine(folder.Path, baseName + "_microphone.wav"), MicFrames);
                var manifest = CreateManifest(folder.Path, OutputMode.Separate, RecordingFormat.Wav, baseName, withPlannedPaths: false);
                new PendingRecordingStore(folder.Path).Save(manifest);
                RecoverySummary summary = await new RecoveryService().RecoverPendingAsync(folder.Path, new AudioConversionService());
                Assert.Empty(summary.Errors);
                RecoveredRecording recovered = Assert.Single(summary.Recovered);
                Assert.Equal(2, recovered.Outcome.FinalOutputPaths.Count);
                Assert.Empty(Directory.GetFiles(folder.Path, "*_2.*"));
            }
            else if (baseName.EndsWith("_single", StringComparison.Ordinal))
            {
                WriteWav(Path.Combine(folder.Path, baseName + ".wav"), SystemFrames);
                var manifest = CreateManifest(folder.Path, OutputMode.Separate, RecordingFormat.Wav, baseName, withPlannedPaths: false);
                manifest.Tracks.RemoveAt(1);
                new PendingRecordingStore(folder.Path).Save(manifest);
                RecoverySummary summary = await new RecoveryService().RecoverPendingAsync(folder.Path, new AudioConversionService());
                Assert.Empty(summary.Errors);
                RecoveredRecording recovered = Assert.Single(summary.Recovered);
                string wav = Assert.Single(recovered.Outcome.FinalOutputPaths);
                Assert.Equal(Path.Combine(folder.Path, baseName + ".wav"), wav);
                Assert.Equal(SystemFrames, new WavReader(wav).FrameCount);
            }
            else if (baseName.EndsWith("_mixed", StringComparison.Ordinal))
            {
                WriteWav(Path.Combine(folder.Path, baseName + "_mixed.wav"), MixedFrames);
                var manifest = CreateManifest(folder.Path, OutputMode.Mixed, RecordingFormat.Wav, baseName, withPlannedPaths: false);
                new PendingRecordingStore(folder.Path).Save(manifest);
                RecoverySummary summary = await new RecoveryService().RecoverPendingAsync(folder.Path, new AudioConversionService());
                Assert.Empty(summary.Errors);
                RecoveredRecording recovered = Assert.Single(summary.Recovered);
                string mixed = Assert.Single(recovered.Outcome.FinalOutputPaths);
                Assert.Equal(MixedFrames, new WavReader(mixed).FrameCount);
                Assert.Empty(Directory.GetFiles(folder.Path, "*_2.*"));
            }
            else
            {
                WriteWav(Path.Combine(folder.Path, baseName + "_system.wav"), SystemFrames);
                WriteWav(Path.Combine(folder.Path, baseName + "_microphone.wav"), MicFrames);
                WriteWav(Path.Combine(folder.Path, baseName + "_mixed.wav"), MixedFrames);
                var manifest = CreateManifest(folder.Path, OutputMode.Both, RecordingFormat.Wav, baseName, withPlannedPaths: false);
                new PendingRecordingStore(folder.Path).Save(manifest);
                RecoverySummary summary = await new RecoveryService().RecoverPendingAsync(folder.Path, new AudioConversionService());
                Assert.Empty(summary.Errors);
                RecoveredRecording recovered = Assert.Single(summary.Recovered);
                Assert.Equal(3, recovered.Outcome.FinalOutputPaths.Count);
                Assert.Empty(Directory.GetFiles(folder.Path, "*_2.*"));
            }
        }
    }

    [Theory]
    [InlineData(OutputMode.Mixed)]
    [InlineData(OutputMode.Both)]
    public async Task Unrelated_legacy_mixed_wav_is_left_untouched_and_parts_are_not_deleted_into_it(OutputMode mode)
    {
        using var folder = new TempFolder();
        string baseName = "2026-12-22_10-00-00_unrelated";
        string sysTemp = Path.Combine(folder.Path, TempName(baseName, "system"));
        string micTemp = Path.Combine(folder.Path, TempName(baseName, "microphone"));
        string legacyMixed = Path.Combine(folder.Path, baseName + "_mixed.wav");
        WriteWav(sysTemp, SystemFrames, 440);
        WriteWav(micTemp, MicFrames, 880);
        WriteWav(legacyMixed, 2400, 660);
        byte[] unrelatedBefore = await File.ReadAllBytesAsync(legacyMixed);
        var manifest = CreateManifest(folder.Path, mode, RecordingFormat.Wav, baseName, withPlannedPaths: false);
        new PendingRecordingStore(folder.Path).Save(manifest);

        RecoverySummary summary = await new RecoveryService().RecoverPendingAsync(folder.Path, new AudioConversionService());

        Assert.Empty(summary.Errors);
        RecoveredRecording recovered = Assert.Single(summary.Recovered);
        Assert.Equal(unrelatedBefore, await File.ReadAllBytesAsync(legacyMixed));
        Assert.Empty(Directory.GetFiles(folder.Path, "*.part"));
        Assert.DoesNotContain(legacyMixed, recovered.Outcome.FinalOutputPaths);

        string newMix = Path.Combine(folder.Path, baseName + "_mixed_2.wav");
        if (mode == OutputMode.Mixed)
        {
            Assert.Equal(newMix, Assert.Single(recovered.Outcome.FinalOutputPaths));
            Assert.Equal(SystemFrames, new WavReader(newMix).FrameCount);
        }
        else
        {
            Assert.Equal(3, recovered.Outcome.FinalOutputPaths.Count);
            Assert.Contains(newMix, recovered.Outcome.FinalOutputPaths);
            Assert.Equal(SystemFrames, new WavReader(Path.Combine(folder.Path, baseName + "_system.wav")).FrameCount);
            Assert.Equal(MicFrames, new WavReader(Path.Combine(folder.Path, baseName + "_microphone.wav")).FrameCount);
        }
    }

    [Theory]
    [InlineData(OutputMode.Mixed)]
    [InlineData(OutputMode.Both)]
    public async Task Genuine_legacy_mixed_wav_is_adopted_without_duplicate_and_parts_are_removed(OutputMode mode)
    {
        using var folder = new TempFolder();
        string baseName = "2026-12-22_10-00-00_genuine";
        string sysTemp = Path.Combine(folder.Path, TempName(baseName, "system"));
        string micTemp = Path.Combine(folder.Path, TempName(baseName, "microphone"));
        string legacyMixed = Path.Combine(folder.Path, baseName + "_mixed.wav");
        WriteWav(sysTemp, SystemFrames, 440);
        WriteWav(micTemp, MicFrames, 880);
        await TimelineMixer.MixFilesAsync(new[] { sysTemp, micTemp }, legacyMixed);
        var manifest = CreateManifest(folder.Path, mode, RecordingFormat.Wav, baseName, withPlannedPaths: false);
        new PendingRecordingStore(folder.Path).Save(manifest);

        RecoverySummary summary = await new RecoveryService().RecoverPendingAsync(folder.Path, new AudioConversionService());

        Assert.Empty(summary.Errors);
        RecoveredRecording recovered = Assert.Single(summary.Recovered);
        Assert.Contains(legacyMixed, recovered.Outcome.FinalOutputPaths);
        Assert.Equal(SystemFrames, new WavReader(legacyMixed).FrameCount);
        Assert.Empty(Directory.GetFiles(folder.Path, "*.part"));
        Assert.Empty(Directory.GetFiles(folder.Path, "*_mixed_2*"));
        Assert.Equal(mode == OutputMode.Mixed ? 1 : 3, recovered.Outcome.FinalOutputPaths.Count);
        if (mode == OutputMode.Both)
        {
            Assert.Equal(SystemFrames, new WavReader(Path.Combine(folder.Path, baseName + "_system.wav")).FrameCount);
            Assert.Equal(MicFrames, new WavReader(Path.Combine(folder.Path, baseName + "_microphone.wav")).FrameCount);
        }
    }

    [Theory]
    [InlineData(OutputMode.Separate)]
    [InlineData(OutputMode.Both)]
    public async Task Existing_valid_final_does_not_absorb_part_audio(OutputMode mode)
    {
        using var folder = new TempFolder();
        string baseName = "2026-12-22_10-00-00_collision";
        string sysFinal = Path.Combine(folder.Path, baseName + "_system.wav");
        string micFinal = Path.Combine(folder.Path, baseName + "_microphone.wav");
        string mixedFinal = Path.Combine(folder.Path, baseName + "_mixed.wav");
        string sysTemp = Path.Combine(folder.Path, TempName(baseName, "system"));
        string micTemp = Path.Combine(folder.Path, TempName(baseName, "microphone"));
        WriteWav(sysTemp, SystemFrames, 440);
        WriteWav(micTemp, MicFrames, 880);
        WriteWav(sysFinal, 2400, 660);
        byte[] existingBefore = await File.ReadAllBytesAsync(sysFinal);
        var manifest = CreateManifest(folder.Path, mode, RecordingFormat.Wav, baseName, withPlannedPaths: true);
        new PendingRecordingStore(folder.Path).Save(manifest);

        RecoverySummary summary = await new RecoveryService().RecoverPendingAsync(folder.Path, new AudioConversionService());

        Assert.Empty(summary.Errors);
        RecoveredRecording recovered = Assert.Single(summary.Recovered);
        Assert.Empty(new PendingRecordingStore(folder.Path).LoadAll());
        Assert.Empty(Directory.GetFiles(folder.Path, "*.part"));
        Assert.Equal(existingBefore, await File.ReadAllBytesAsync(sysFinal));
        Assert.DoesNotContain(sysFinal, recovered.Outcome.FinalOutputPaths);

        string newSys = Path.Combine(folder.Path, baseName + "_system_2.wav");
        Assert.Contains(newSys, recovered.Outcome.FinalOutputPaths);
        Assert.Equal(SystemFrames, new WavReader(newSys).FrameCount);
        Assert.Equal(MicFrames, new WavReader(micFinal).FrameCount);
        if (mode == OutputMode.Both)
        {
            Assert.Contains(mixedFinal, recovered.Outcome.FinalOutputPaths);
            Assert.Equal(MixedFrames, new WavReader(mixedFinal).FrameCount);
        }
    }

    [Fact]
    public async Task Legacy_manifest_with_mp3_target_keeps_wav_and_offers_conversion()
    {
        using var folder = new TempFolder();
        string baseName = "2026-12-22_10-00-00_legacy";
        WriteWav(Path.Combine(folder.Path, baseName + "_system.wav"), SystemFrames);
        var manifest = CreateManifest(folder.Path, OutputMode.Separate, RecordingFormat.Mp3, baseName, withPlannedPaths: false);
        manifest.Tracks.RemoveAt(1);
        manifest.Tracks[0].TempFileName = TempName(baseName, "system");
        // Keep the legacy single-track name so the existing final file matches the manifest.
        manifest.Tracks[0].SourceKey = "";
        manifest.Tracks[0].TempFileName = TempName(baseName, "");
        // Write the legacy single-track final name instead of the two-track one.
        File.Move(Path.Combine(folder.Path, baseName + "_system.wav"), Path.Combine(folder.Path, baseName + ".wav"));
        new PendingRecordingStore(folder.Path).Save(manifest);

        RecoverySummary summary = await new RecoveryService().RecoverPendingAsync(folder.Path, new AudioConversionService());

        Assert.Empty(summary.Errors);
        RecoveredRecording recovered = Assert.Single(summary.Recovered);
        Assert.True(recovered.Outcome.NeedsConversion);
        string wav = Assert.Single(recovered.Outcome.WavOutputPaths);
        Assert.Equal(Path.Combine(folder.Path, baseName + ".wav"), wav);
        Assert.Empty(new PendingRecordingStore(folder.Path).LoadAll());
    }

    [Fact]
    public async Task Mp3_crash_during_conversion_reuses_finished_file_and_finishes_the_rest()
    {
        using var folder = new TempFolder();
        string baseName = "2026-12-22_10-00-00_partial";
        string sysFinal = Path.Combine(folder.Path, baseName + "_system.wav");
        string micFinal = Path.Combine(folder.Path, baseName + "_microphone.wav");
        WriteWav(sysFinal, SystemFrames, 440);
        WriteWav(micFinal, MicFrames, 880);
        var manifest = CreateManifest(folder.Path, OutputMode.Separate, RecordingFormat.Mp3, baseName, withPlannedPaths: true);
        new PendingRecordingStore(folder.Path).Save(manifest);

        // Simulate a crash after the first track finished converting (WAV deleted, MP3 written).
        var converter = new AudioConversionService();
        ConversionResult first = await converter.ConvertAsync(new ConversionRequest(sysFinal, folder.Path, RecordingFormat.Mp3, 192, DeleteOriginalAfterSuccess: true));
        Assert.True(first.Succeeded, first.Error);
        Assert.False(File.Exists(sysFinal));

        RecoverySummary summary = await new RecoveryService().RecoverPendingAsync(folder.Path, new AudioConversionService());

        Assert.Empty(summary.Errors);
        RecoveredRecording recovered = Assert.Single(summary.Recovered);
        Assert.Equal(2, recovered.Outcome.FinalOutputPaths.Count);
        Assert.Contains(first.OutputPath!, recovered.Outcome.FinalOutputPaths);
        Assert.All(recovered.Outcome.FinalOutputPaths, p => Assert.True(File.Exists(p)));
        Assert.Empty(Directory.GetFiles(folder.Path, "*_2.*"));
        Assert.Empty(new PendingRecordingStore(folder.Path).LoadAll());
    }

    [Fact]
    public async Task Unrecoverable_manifest_is_kept_until_dismissed_for_good()
    {
        using var folder = new TempFolder();
        string baseName = "2026-12-22_10-00-00_lost";
        var manifest = CreateManifest(folder.Path, OutputMode.Separate, RecordingFormat.Wav, baseName, withPlannedPaths: true);
        var store = new PendingRecordingStore(folder.Path);
        string manifestPath = store.Save(manifest);

        RecoverySummary summary = await new RecoveryService().RecoverPendingAsync(folder.Path, new AudioConversionService());
        Assert.Empty(summary.Recovered);
        Assert.Single(summary.Errors);
        Assert.Contains("No repairable track WAV files", summary.Errors[0]);
        Assert.Single(store.LoadAll());

        var dismissed = store.DismissAll();
        Assert.Single(dismissed);
        Assert.Empty(store.LoadAll());
        Assert.False(File.Exists(manifestPath));
        Assert.True(File.Exists(manifestPath + ".dismissed"));
    }
}
