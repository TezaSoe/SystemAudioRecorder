using TezaSoe.SystemAudioRecording.Core.Models;

namespace TezaSoe.SystemAudioRecording.Core.Audio;

public static class Mixer
{
    /// <summary>Adds stereo tracks, saturating to [-1, 1]. All spans hold the same number of float samples.</summary>
    public static void Mix(Span<float> destination, ReadOnlySpan<float> source, ReadOnlySpan<float> additional)
    {
        int length = Math.Min(destination.Length, Math.Min(source.Length, additional.Length));
        for (int i = 0; i < length; i++)
            destination[i] = Math.Clamp(source[i] + additional[i], -1f, 1f);
    }

    public static void MixInPlace(Span<float> destination, ReadOnlySpan<float> addition)
    {
        int length = Math.Min(destination.Length, addition.Length);
        for (int i = 0; i < length; i++)
            destination[i] = Math.Clamp(destination[i] + addition[i], -1f, 1f);
    }
}

/// <summary>Mixes two or more finalized 48 kHz stereo WAV track files by streaming fixed-size buffers.</summary>
public static class TimelineMixer
{
    public static async Task MixFilesAsync(IReadOnlyList<string> inputPaths, string destinationPath, IProgress<double>? progress = null, CancellationToken cancellationToken = default)
    {
        if (inputPaths.Count == 0)
            throw new ArgumentException("At least one track is required.", nameof(inputPaths));

        var readers = new List<WavReader>();
        try
        {
            foreach (string path in inputPaths)
                readers.Add(new WavReader(path));

            long totalFrames = readers.Max(r => r.FrameCount);
            const int blockFrames = 48_000;
            var mix = new float[blockFrames * 2];
            var scratch = new float[blockFrames * 2];
            string tempPath;
            await using (var writer = new WavWriter(Path.Combine(Path.GetDirectoryName(destinationPath)!, Path.GetFileName(destinationPath) + ".mixpart")))
            {
                tempPath = writer.TempPath;
                long written = 0;
                while (written < totalFrames)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    int frames = (int)Math.Min(blockFrames, totalFrames - written);
                    Array.Clear(mix);
                    foreach (var reader in readers)
                    {
                        int read = reader.ReadFrames(scratch, frames);
                        if (read > 0)
                            Mixer.MixInPlace(mix.AsSpan(0, read * 2), scratch.AsSpan(0, read * 2));
                    }

                    writer.WriteFrames(mix, frames);
                    written += frames;
                    progress?.Report(written / (double)totalFrames);
                }

                await writer.FinishAsync(cancellationToken);
            }

            File.Move(tempPath, destinationPath, overwrite: false);
        }
        finally
        {
            foreach (var reader in readers)
                reader.Dispose();
        }
    }
}
