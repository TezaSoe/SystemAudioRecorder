using SystemAudioRecording.Core.Audio;
using SystemAudioRecording.Core.Conversion;
using SystemAudioRecording.Core.Models;
using SystemAudioRecording.Core.Utilities;

namespace SystemAudioRecording.Core.Recovery;

/// <summary>
/// Turns continuously written track WAVs into the requested output files. Used for normal stops and crash recovery.
/// In mixed mode the track WAVs are streamed into one mixed WAV and removed afterwards.
/// </summary>
public static class RecordingFinalizer
{
    public static async Task<FinalizationOutcome> FinalizeAsync(
        RecordingManifest manifest,
        IAudioConversionService converter,
        bool convertToTargetFormat,
        IProgress<double>? progress = null,
        CancellationToken cancellationToken = default)
    {
        string folder = manifest.SaveFolder;
        if (!Directory.Exists(folder))
            throw new DirectoryNotFoundException($"The save folder is missing: {folder}");

        var availableTracks = new List<(TrackManifest Track, string TempPath, long Frames)>();
        foreach (TrackManifest track in manifest.Tracks)
        {
            string tempPath = Path.Combine(folder, Path.GetFileName(track.TempFileName));
            if (!File.Exists(tempPath))
                continue;
            long frames;
            try
            {
                frames = WavRepair.RepairInPlace(tempPath);
            }
            catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException)
            {
                continue;
            }

            if (frames > 0)
                availableTracks.Add((track, tempPath, frames));
        }

        if (availableTracks.Count == 0)
            throw new InvalidDataException("No repairable track WAV files were found for this recording.");

        var wavOutputs = new List<string>();
        var finalOutputs = new List<string>();
        var finalTracks = new List<TrackFinalization>();
        string baseName = manifest.BaseName;

        bool mixedRequested = manifest.OutputMode is OutputMode.Mixed or OutputMode.Both;
        bool separateRequested = manifest.OutputMode is OutputMode.Separate or OutputMode.Both;
        bool singleTrack = availableTracks.Count == 1;

        if (!singleTrack && mixedRequested)
        {
            string mixedBase = MakeUniqueBase(folder, baseName, ".wav");
            string mixedPath = Path.Combine(folder, mixedBase + ".wav");
            try
            {
                await TimelineMixer.MixFilesAsync(availableTracks.Select(t => t.TempPath).ToList(), mixedPath, progress, cancellationToken).ConfigureAwait(false);
            }
            catch
            {
                // Leave the intact tracks on disk so a later recovery can retry the mix.
                throw;
            }

            wavOutputs.Add(mixedPath);
            if (manifest.OutputMode == OutputMode.Mixed)
            {
                foreach (var track in availableTracks)
                {
                    finalTracks.Add(new TrackFinalization(track.Track.SourceKey, track.Track.Kind, track.Track.DisplayName, mixedPath));
                    TryDelete(track.TempPath);
                }
            }
        }

        if (separateRequested || singleTrack)
        {
            bool usePlainBase = singleTrack;
            foreach (var track in availableTracks)
            {
                if (mixedRequested && !separateRequested && !singleTrack)
                    break;
                string desired = usePlainBase ? manifest.BaseName : $"{manifest.BaseName}_{track.Track.SourceKey}";
                string target = MakeUniqueBase(folder, desired, ".wav") + ".wav";
                File.Move(track.TempPath, target, overwrite: false);
                wavOutputs.Add(target);
                finalTracks.Add(new TrackFinalization(track.Track.SourceKey, track.Track.Kind, track.Track.DisplayName, target));
            }
        }

        bool needsConversion = convertToTargetFormat && manifest.Format != RecordingFormat.Wav;
        if (!needsConversion)
        {
            return new FinalizationOutcome(
                baseName,
                wavOutputs,
                wavOutputs.ToList(),
                finalTracks,
                [],
                !convertToTargetFormat && manifest.Format != RecordingFormat.Wav,
                !convertToTargetFormat && manifest.Format != RecordingFormat.Wav
                    ? $"Recovered WAV; the original {manifest.Format} conversion was not completed."
                    : null);
        }

        int bitrate = manifest.Format == RecordingFormat.Mp3
            ? Math.Clamp(manifest.BitrateKbps, 64, 320)
            : Math.Clamp(manifest.BitrateKbps, 24, 256);
        var conversionErrors = new List<string>();
        var convertedByWav = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (string wavPath in wavOutputs.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            ConversionResult result = await converter.ConvertAsync(
                new ConversionRequest(wavPath, folder, manifest.Format, bitrate, DeleteOriginalAfterSuccess: true),
                progress,
                cancellationToken).ConfigureAwait(false);
            if (result.Succeeded && result.OutputPath is not null)
            {
                convertedByWav[wavPath] = result.OutputPath;
                finalOutputs.Add(result.OutputPath);
            }
            else
            {
                convertedByWav[wavPath] = wavPath;
                finalOutputs.Add(wavPath);
                conversionErrors.Add($"{Path.GetFileName(wavPath)}: {result.Error ?? "conversion failed"}");
            }
        }

        var convertedTracks = finalTracks
            .Select(t => t with { WavPath = convertedByWav.GetValueOrDefault(t.WavPath, t.WavPath) })
            .ToList();

        string? message = conversionErrors.Count > 0
            ? "The WAV recording was kept because conversion to " + manifest.Format + " failed: " + string.Join("; ", conversionErrors)
            : null;
        return new FinalizationOutcome(
            baseName,
            wavOutputs,
            finalOutputs,
            convertedTracks,
            conversionErrors,
            false,
            message);
    }

    private static string MakeUniqueBase(string directory, string desiredBase, string extension)
    {
        string unique = FileNames.GetUniquePath(directory, desiredBase, extension);
        return Path.GetFileNameWithoutExtension(unique);
    }

    private static void TryDelete(string path)
    {
        try
        {
            if (File.Exists(path))
                File.Delete(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }
}

/// <summary>Scans the save folder for unfinished recordings and repairs them without auto-converting to MP3/Opus.</summary>
public sealed class RecoveryService
{
    public async Task<RecoverySummary> RecoverPendingAsync(
        string saveFolder,
        IAudioConversionService converter,
        IProgress<double>? progress = null,
        CancellationToken cancellationToken = default)
    {
        var store = new PendingRecordingStore(saveFolder);
        var recovered = new List<RecoveredRecording>();
        var errors = new List<string>();
        foreach (var (manifestPath, manifest) in store.LoadAll())
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                if (!Directory.Exists(manifest.SaveFolder))
                {
                    errors.Add($"Unfinished recording {manifest.BaseName}: save folder is missing.");
                    continue;
                }

                FinalizationOutcome outcome = await RecordingFinalizer.FinalizeAsync(
                    manifest, converter, convertToTargetFormat: false, progress, cancellationToken).ConfigureAwait(false);
                store.Delete(manifestPath);
                recovered.Add(new RecoveredRecording(manifest.Id, manifest.BaseName, manifest.Format, manifest.BitrateKbps, outcome, manifest.StartedAt));
            }
            catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or NotSupportedException or InvalidOperationException)
            {
                errors.Add($"Unfinished recording {manifest.BaseName}: {ex.Message}");
            }
        }

        return new RecoverySummary(recovered, errors);
    }
}
