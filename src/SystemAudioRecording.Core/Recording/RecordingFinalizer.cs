using SystemAudioRecording.Core.Audio;
using SystemAudioRecording.Core.Conversion;
using SystemAudioRecording.Core.Models;
using SystemAudioRecording.Core.Utilities;

namespace SystemAudioRecording.Core.Recovery;

/// <summary>
/// Turns continuously written track WAVs into the requested output files. Used for normal stops and crash recovery.
/// Finalization is restartable: planned final paths are recorded in the manifest before any rename, so a later
/// repair can recognise finished files, finish a missing conversion and never create duplicates or overwrite audio.
/// </summary>
public static class RecordingFinalizer
{
    private sealed record AvailableTrack(TrackManifest Track, string Path, bool IsTemp, long Frames);

    public static async Task<FinalizationOutcome> FinalizeAsync(
        RecordingManifest manifest,
        IAudioConversionService converter,
        bool convertToTargetFormat,
        IProgress<double>? progress = null,
        CancellationToken cancellationToken = default,
        PendingRecordingStore? store = null)
    {
        string folder = manifest.SaveFolder;
        if (!Directory.Exists(folder))
            throw new DirectoryNotFoundException($"The save folder is missing: {folder}");

        bool mixedRequested = manifest.OutputMode is OutputMode.Mixed or OutputMode.Both;
        bool separateRequested = manifest.OutputMode is OutputMode.Separate or OutputMode.Both;
        string baseName = manifest.BaseName;

        var availableTracks = new List<AvailableTrack>();
        var alreadyConvertedTracks = new List<(TrackManifest Track, string ConvertedPath)>();

        foreach (TrackManifest track in manifest.Tracks)
        {
            string tempPath = Path.Combine(folder, Path.GetFileName(track.TempFileName));
            if (File.Exists(tempPath) && TryGetFrames(tempPath, out long tempFrames))
            {
                availableTracks.Add(new AvailableTrack(track, tempPath, IsTemp: true, tempFrames));
                continue;
            }

            string? existingFinal = FindExistingTrackWav(manifest, track, folder);
            if (existingFinal is not null)
            {
                TryGetFrames(existingFinal, out long finalFrames);
                availableTracks.Add(new AvailableTrack(track, existingFinal, IsTemp: false, finalFrames));
                continue;
            }

            if (manifest.Format != RecordingFormat.Wav)
            {
                string plannedWav = !string.IsNullOrWhiteSpace(track.FinalPath)
                    ? track.FinalPath
                    : LegacyTrackFinalPath(manifest, track, folder);
                string converted = ConvertedPath(plannedWav, manifest.Format);
                if (File.Exists(converted) && new FileInfo(converted).Length > 0)
                    alreadyConvertedTracks.Add((track, converted));
            }
        }

        string? existingMixed = null;
        bool existingMixedByLegacyName = false;
        if (mixedRequested && manifest.Tracks.Count > 1)
        {
            string? plannedMixed = FindExistingMixedWav(manifest, folder, out existingMixedByLegacyName);
            if (plannedMixed is not null)
                existingMixed = plannedMixed;
        }

        string? alreadyConvertedMixed = null;
        if (mixedRequested && manifest.Tracks.Count > 1 && existingMixed is null && manifest.Format != RecordingFormat.Wav)
        {
            string mixedBase = !string.IsNullOrWhiteSpace(manifest.MixedFinalPath)
                ? manifest.MixedFinalPath
                : LegacyMixedPath(manifest, folder);
            string convertedMixed = ConvertedPath(mixedBase, manifest.Format);
            if (File.Exists(convertedMixed) && new FileInfo(convertedMixed).Length > 0)
                alreadyConvertedMixed = convertedMixed;
        }

        if (availableTracks.Count == 0 && existingMixed is null && alreadyConvertedTracks.Count == 0 && alreadyConvertedMixed is null)
            throw new InvalidDataException("No repairable track WAV files were found for this recording.");

        if (availableTracks.Count == 0 && existingMixed is null)
        {
            // A previous finalization already converted everything; register those files instead of converting again.
            var finished = new List<string>();
            var finishedTracks = new List<TrackFinalization>();
            foreach (var (track, convertedPath) in alreadyConvertedTracks)
            {
                finished.Add(convertedPath);
                finishedTracks.Add(new TrackFinalization(track.SourceKey, track.Kind, track.DisplayName, convertedPath));
            }
            if (alreadyConvertedMixed is not null)
            {
                finished.Add(alreadyConvertedMixed);
                foreach (TrackManifest track in manifest.Tracks)
                    finishedTracks.Add(new TrackFinalization(track.SourceKey, track.Kind, track.DisplayName, alreadyConvertedMixed));
            }
            return new FinalizationOutcome(
                baseName,
                [],
                finished.Distinct(StringComparer.OrdinalIgnoreCase).ToList(),
                finishedTracks,
                [],
                false,
                null);
        }

        bool singleTrack = availableTracks.Count == 1;

        // A mix found only under the legacy name might belong to some other recording. When track
        // parts are still present, render this recording's mix and adopt the existing file only if
        // the audio matches; otherwise keep it untouched and save the new mix under a unique name.
        string? preRenderedMixedTemp = null;
        if (mixedRequested && !singleTrack && existingMixed is not null && existingMixedByLegacyName && availableTracks.Any(t => t.IsTemp))
        {
            string tempToCompare = Path.Combine(folder, "." + Guid.NewGuid().ToString("N") + ".mixed.wav.tmp");
            try
            {
                await TimelineMixer.MixFilesAsync(availableTracks.Select(t => t.Path).ToList(), tempToCompare, progress, cancellationToken).ConfigureAwait(false);
                if (HaveSameAudio(existingMixed, tempToCompare))
                {
                    TryDelete(tempToCompare);
                }
                else
                {
                    preRenderedMixedTemp = tempToCompare;
                    existingMixed = null;
                }
            }
            catch
            {
                TryDelete(tempToCompare);
                throw;
            }
        }

        bool needMix = mixedRequested && !singleTrack && existingMixed is null;
        bool needSeparate = separateRequested || singleTrack;

        // Record every planned final path in the manifest before any rename or mix happens.
        if (needSeparate)
        {
            foreach (AvailableTrack track in availableTracks)
            {
                TrackManifest item = track.Track;
                if (!track.IsTemp)
                {
                    if (string.IsNullOrWhiteSpace(item.FinalPath))
                        item.FinalPath = track.Path;
                }
                else if (string.IsNullOrWhiteSpace(item.FinalPath))
                {
                    string desired = manifest.Tracks.Count == 1 ? baseName : $"{baseName}_{item.SourceKey}";
                    string candidate = Path.Combine(folder, desired + ".wav");
                    item.FinalPath = !File.Exists(candidate) ? candidate : FileNames.GetUniquePath(folder, desired, ".wav");
                }
            }
        }

        if (needMix && string.IsNullOrWhiteSpace(manifest.MixedFinalPath))
        {
            string desired = baseName + "_mixed";
            string candidate = Path.Combine(folder, desired + ".wav");
            manifest.MixedFinalPath = !File.Exists(candidate) ? candidate : FileNames.GetUniquePath(folder, desired, ".wav");
        }

        if (existingMixed is not null && string.IsNullOrWhiteSpace(manifest.MixedFinalPath))
            manifest.MixedFinalPath = existingMixed;

        store?.Save(manifest);

        var wavOutputs = new List<string>();
        var finalTracks = new List<TrackFinalization>();

        if (!singleTrack && mixedRequested)
        {
            string mixedPath;
            if (existingMixed is not null)
            {
                mixedPath = existingMixed;
            }
            else
            {
                mixedPath = manifest.MixedFinalPath!;
                string tempMixed = preRenderedMixedTemp
                    ?? Path.Combine(folder, "." + Guid.NewGuid().ToString("N") + ".mixed.wav.tmp");
                try
                {
                    if (preRenderedMixedTemp is null)
                        await TimelineMixer.MixFilesAsync(availableTracks.Select(t => t.Path).ToList(), tempMixed, progress, cancellationToken).ConfigureAwait(false);
                    if (File.Exists(mixedPath))
                        throw new IOException($"The mixed output already exists: {mixedPath}");
                    File.Move(tempMixed, mixedPath, overwrite: false);
                }
                catch
                {
                    TryDelete(tempMixed);
                    throw;
                }
            }

            wavOutputs.Add(mixedPath);
            if (manifest.OutputMode == OutputMode.Mixed)
            {
                foreach (AvailableTrack track in availableTracks)
                {
                    finalTracks.Add(new TrackFinalization(track.Track.SourceKey, track.Track.Kind, track.Track.DisplayName, mixedPath));
                    if (track.IsTemp)
                        TryDelete(track.Path);
                }
            }
        }

        if (separateRequested || singleTrack)
        {
            foreach (AvailableTrack track in availableTracks)
            {
                if (mixedRequested && !separateRequested && !singleTrack)
                    break;
                string target = track.Track.FinalPath!;
                if (track.IsTemp)
                {
                    if (File.Exists(target))
                    {
                        if (!TryGetFrames(target, out _))
                        {
                            string desired = Path.GetFileNameWithoutExtension(target);
                            target = FileNames.GetUniquePath(folder, desired, ".wav");
                            track.Track.FinalPath = target;
                            store?.Save(manifest);
                            File.Move(track.Path, target, overwrite: false);
                        }
                    }
                    else
                    {
                        File.Move(track.Path, target, overwrite: false);
                    }
                }
                wavOutputs.Add(target);
                finalTracks.Add(new TrackFinalization(track.Track.SourceKey, track.Track.Kind, track.Track.DisplayName, target));
            }
        }

        var preConvertedOutputs = new List<string>();
        foreach (var (track, convertedPath) in alreadyConvertedTracks)
        {
            preConvertedOutputs.Add(convertedPath);
            finalTracks.Add(new TrackFinalization(track.SourceKey, track.Kind, track.DisplayName, convertedPath));
        }
        if (alreadyConvertedMixed is not null)
            preConvertedOutputs.Add(alreadyConvertedMixed);

        bool needsConversion = convertToTargetFormat && manifest.Format != RecordingFormat.Wav;
        if (!needsConversion)
        {
            var finalOutputs = wavOutputs.Concat(preConvertedOutputs).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            bool needsConversionOffer = manifest.Format != RecordingFormat.Wav && wavOutputs.Count > 0;
            return new FinalizationOutcome(
                baseName,
                wavOutputs,
                finalOutputs,
                finalTracks,
                [],
                needsConversionOffer,
                needsConversionOffer
                    ? $"Recovered WAV; the original {manifest.Format} conversion was not completed."
                    : null);
        }

        int bitrate = manifest.Format == RecordingFormat.Mp3
            ? Math.Clamp(manifest.BitrateKbps, 64, 320)
            : Math.Clamp(manifest.BitrateKbps, 24, 256);
        var conversionErrors = new List<string>();
        var convertedByWav = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var finalOutputList = new List<string>(preConvertedOutputs);
        foreach (string wavPath in wavOutputs.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            string expectedConverted = ConvertedPath(wavPath, manifest.Format);
            if (File.Exists(expectedConverted) && new FileInfo(expectedConverted).Length > 0)
            {
                // The previous conversion finished the output but not the cleanup; reuse it instead of duplicating.
                convertedByWav[wavPath] = expectedConverted;
                finalOutputList.Add(expectedConverted);
                TryDelete(wavPath);
                continue;
            }

            ConversionResult result = await converter.ConvertAsync(
                new ConversionRequest(wavPath, folder, manifest.Format, bitrate, DeleteOriginalAfterSuccess: true),
                progress,
                cancellationToken).ConfigureAwait(false);
            if (result.Succeeded && result.OutputPath is not null)
            {
                convertedByWav[wavPath] = result.OutputPath;
                finalOutputList.Add(result.OutputPath);
            }
            else
            {
                convertedByWav[wavPath] = wavPath;
                finalOutputList.Add(wavPath);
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
            finalOutputList.Distinct(StringComparer.OrdinalIgnoreCase).ToList(),
            convertedTracks,
            conversionErrors,
            false,
            message);
    }

    private static bool TryGetFrames(string path, out long frames)
    {
        try
        {
            frames = WavRepair.RepairInPlace(path);
            return frames > 0;
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or EndOfStreamException)
        {
            frames = 0;
            return false;
        }
    }

    private static string LegacyTrackFinalPath(RecordingManifest manifest, TrackManifest track, string folder)
    {
        string desired = manifest.Tracks.Count == 1 ? manifest.BaseName : $"{manifest.BaseName}_{track.SourceKey}";
        return Path.Combine(folder, desired + ".wav");
    }

    private static string LegacyMixedPath(RecordingManifest manifest, string folder) =>
        Path.Combine(folder, manifest.BaseName + "_mixed.wav");

    private static string? FindExistingTrackWav(RecordingManifest manifest, TrackManifest track, string folder)
    {
        if (!string.IsNullOrWhiteSpace(track.FinalPath) && File.Exists(track.FinalPath) && TryGetFrames(track.FinalPath, out _))
            return track.FinalPath;
        string legacy = LegacyTrackFinalPath(manifest, track, folder);
        if (File.Exists(legacy) && (string.IsNullOrWhiteSpace(track.FinalPath) || !string.Equals(legacy, track.FinalPath, StringComparison.Ordinal)) && TryGetFrames(legacy, out _))
            return legacy;
        return null;
    }

    private static string? FindExistingMixedWav(RecordingManifest manifest, string folder, out bool foundByLegacyName)
    {
        foundByLegacyName = false;
        if (!string.IsNullOrWhiteSpace(manifest.MixedFinalPath) && File.Exists(manifest.MixedFinalPath) && TryGetFrames(manifest.MixedFinalPath, out _))
            return manifest.MixedFinalPath;
        string legacy = LegacyMixedPath(manifest, folder);
        if (File.Exists(legacy) && (string.IsNullOrWhiteSpace(manifest.MixedFinalPath) || !string.Equals(legacy, manifest.MixedFinalPath, StringComparison.Ordinal)) && TryGetFrames(legacy, out _))
        {
            foundByLegacyName = true;
            return legacy;
        }
        return null;
    }

    private static bool HaveSameAudio(string firstPath, string secondPath)
    {
        try
        {
            using var first = new WavReader(firstPath);
            using var second = new WavReader(secondPath);
            if (first.SampleRate != second.SampleRate || first.Channels != second.Channels || first.FrameCount != second.FrameCount)
                return false;
            const int blockFrames = 48_000;
            var firstBlock = new float[blockFrames * 2];
            var secondBlock = new float[blockFrames * 2];
            while (true)
            {
                int firstRead = first.ReadFrames(firstBlock, blockFrames);
                int secondRead = second.ReadFrames(secondBlock, blockFrames);
                if (firstRead != secondRead)
                    return false;
                if (firstRead == 0)
                    return true;
                if (!firstBlock.AsSpan(0, firstRead * 2).SequenceEqual(secondBlock.AsSpan(0, secondRead * 2)))
                    return false;
            }
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or EndOfStreamException)
        {
            return false;
        }
    }

    private static string ConvertedPath(string wavPath, RecordingFormat format) =>
        Path.Combine(Path.GetDirectoryName(wavPath) ?? "", Path.GetFileNameWithoutExtension(wavPath) + FormatInfo.Extension(format));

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

/// <summary>Scans the save folder for unfinished recordings and repairs them without auto-converting legacy crashes.</summary>
public sealed class RecoveryService
{
    public async Task<RecoverySummary> RecoverPendingAsync(
        string saveFolder,
        IAudioConversionService converter,
        IProgress<double>? progress = null,
        CancellationToken cancellationToken = default,
        string? excludeManifestId = null)
    {
        var store = new PendingRecordingStore(saveFolder);
        var recovered = new List<RecoveredRecording>();
        var errors = new List<string>();
        foreach (var (manifestPath, manifest) in store.LoadAll())
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (excludeManifestId is not null && manifest.Id == excludeManifestId)
                continue;
            try
            {
                if (!Directory.Exists(manifest.SaveFolder))
                {
                    errors.Add($"Unfinished recording {manifest.BaseName}: save folder is missing.");
                    continue;
                }

                // A manifest with planned final paths crashed inside finalization: finish that work,
                // including a conversion the finished finalization would have completed.
                bool finalizationStarted = !string.IsNullOrWhiteSpace(manifest.MixedFinalPath)
                    || manifest.Tracks.Any(t => !string.IsNullOrWhiteSpace(t.FinalPath));
                FinalizationOutcome outcome = await RecordingFinalizer.FinalizeAsync(
                    manifest, converter, convertToTargetFormat: finalizationStarted, progress, cancellationToken, store).ConfigureAwait(false);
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
