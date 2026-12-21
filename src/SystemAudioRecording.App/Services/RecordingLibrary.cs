using SystemAudioRecording.Core.Audio;

namespace SystemAudioRecording.App.Services;

public sealed record RecordingFileInfo(
    string Path,
    string FileName,
    string Format,
    long SizeBytes,
    DateTimeOffset CreatedAt,
    TimeSpan? Duration);

public interface IRecordingLibrary
{
    IReadOnlyList<RecordingFileInfo> Scan(string folder);
    string? Rename(string path, string newFileName, out string? error);
    bool Delete(string path, out string? error);
}

public sealed class RecordingLibrary : IRecordingLibrary
{
    private static readonly string[] AudioExtensions = [".wav", ".mp3", ".opus", ".ogg"];

    public IReadOnlyList<RecordingFileInfo> Scan(string folder)
    {
        var results = new List<RecordingFileInfo>();
        if (string.IsNullOrWhiteSpace(folder) || !Directory.Exists(folder))
            return results;

        try
        {
            foreach (string path in Directory.EnumerateFiles(folder))
            {
                string fileName = System.IO.Path.GetFileName(path);
                if (fileName.StartsWith('.'))
                    continue;
                if (fileName.EndsWith(".part", StringComparison.OrdinalIgnoreCase)
                    || fileName.EndsWith(".mixpart", StringComparison.OrdinalIgnoreCase)
                    || fileName.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase))
                    continue;
                string extension = System.IO.Path.GetExtension(path);
                if (!AudioExtensions.Contains(extension, StringComparer.OrdinalIgnoreCase))
                    continue;
                try
                {
                    var info = new FileInfo(path);
                    if (!info.Exists)
                        continue;
                    results.Add(new RecordingFileInfo(
                        path,
                        fileName,
                        FormatLabel(extension),
                        info.Length,
                        info.CreationTimeUtc == default ? new DateTimeOffset(info.LastWriteTimeUtc, TimeSpan.Zero) : new DateTimeOffset(info.CreationTimeUtc, TimeSpan.Zero),
                        AudioMetadata.TryGetDuration(path, extension)));
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }

        return results.OrderByDescending(r => r.CreatedAt).ThenByDescending(r => r.FileName, StringComparer.OrdinalIgnoreCase).ToList();
    }

    public string? Rename(string path, string newFileName, out string? error)
    {
        error = null;
        if (!File.Exists(path))
        {
            error = "The recording no longer exists.";
            return null;
        }

        string trimmed = newFileName.Trim();
        string currentExtension = System.IO.Path.GetExtension(path);
        if (string.IsNullOrWhiteSpace(trimmed))
        {
            error = "Enter a file name.";
            return null;
        }

        if (System.IO.Path.GetExtension(trimmed).Length == 0)
            trimmed += currentExtension;
        if (!Core.Utilities.FileNames.IsValidFileName(trimmed)
            || !AudioExtensions.Contains(System.IO.Path.GetExtension(trimmed), StringComparer.OrdinalIgnoreCase))
        {
            error = "Enter a valid audio file name (WAV, MP3, Opus or Ogg).";
            return null;
        }

        string folder = System.IO.Path.GetDirectoryName(path) ?? "";
        string target = System.IO.Path.Combine(folder, trimmed);
        if (string.Equals(target, path, StringComparison.Ordinal))
            return path;
        if (File.Exists(target) || File.Exists(target + ".part"))
        {
            error = "A file with that name already exists.";
            return null;
        }

        try
        {
            File.Move(path, target);
            return target;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            error = $"Could not rename the file: {ex.Message}";
            return null;
        }
    }

    public bool Delete(string path, out string? error)
    {
        error = null;
        try
        {
            if (!File.Exists(path))
            {
                error = "The recording no longer exists.";
                return false;
            }

            File.Delete(path);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            error = $"Could not delete the file: {ex.Message}";
            return false;
        }
    }

    private static string FormatLabel(string extension) => extension.ToLowerInvariant() switch
    {
        ".wav" => "WAV",
        ".mp3" => "MP3",
        ".opus" => "Opus",
        ".ogg" => "Ogg",
        _ => extension.TrimStart('.').ToUpperInvariant(),
    };
}

public static class AudioMetadata
{
    public static TimeSpan? TryGetDuration(string path, string extension)
    {
        try
        {
            return extension.ToLowerInvariant() switch
            {
                ".wav" => ReadWavDuration(path),
                ".opus" or ".ogg" => ReadOggDuration(path),
                ".mp3" => ReadMp3Duration(path),
                _ => null,
            };
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or ArgumentException)
        {
            return null;
        }
    }

    private static TimeSpan? ReadWavDuration(string path)
    {
        using var reader = new WavReader(path);
        return reader.FrameCount > 0 && reader.SampleRate > 0 ? reader.Duration : null;
    }

    private static TimeSpan? ReadOggDuration(string path)
    {
        using FileStream stream = File.OpenRead(path);
        long length = stream.Length;
        int window = (int)Math.Min(length, 64 * 1024);
        byte[] buffer = new byte[window];
        stream.Seek(length - window, SeekOrigin.Begin);
        stream.ReadExactly(buffer);
        for (int i = window - 27; i >= 0; i--)
        {
            if (buffer[i] == 'O' && buffer[i + 1] == 'g' && buffer[i + 2] == 'g' && buffer[i + 3] == 'S')
            {
                long granule = BitConverter.ToInt64(buffer, i + 6);
                if (granule > 0)
                    return TimeSpan.FromSeconds(granule / 48000d);
                break;
            }
        }

        return null;
    }

    private static TimeSpan? ReadMp3Duration(string path)
    {
        using FileStream stream = File.OpenRead(path);
        long length = stream.Length;
        byte[] header = new byte[10];
        if (stream.Read(header, 0, 10) == 10 && header[0] == 'I' && header[1] == 'D' && header[2] == '3')
        {
            int size = ((header[6] & 0x7F) << 21) | ((header[7] & 0x7F) << 14) | ((header[8] & 0x7F) << 7) | (header[9] & 0x7F);
            stream.Seek(10 + size, SeekOrigin.Begin);
        }
        else
        {
            stream.Seek(0, SeekOrigin.Begin);
        }

        long audioStart = stream.Position;
        byte[] scan = new byte[Math.Min(16 * 1024, Math.Max(0, length - audioStart))];
        int read = stream.Read(scan, 0, scan.Length);
        for (int i = 0; i + 4 <= read; i++)
        {
            if (scan[i] != 0xFF || (scan[i + 1] & 0xE0) != 0xE0)
                continue;
            int version = (scan[i + 1] >> 3) & 0x03;
            int layer = (scan[i + 1] >> 1) & 0x03;
            if (version == 1 || layer == 0)
                continue;
            int bitrateIndex = (scan[i + 2] >> 4) & 0x0F;
            int sampleRateIndex = (scan[i + 2] >> 2) & 0x03;
            if (bitrateIndex is 0 or 15 || sampleRateIndex == 3)
                continue;
            int[] bitratesMpeg1Layer3 = [0, 32, 40, 48, 56, 64, 80, 96, 112, 128, 160, 192, 224, 256, 320, 0];
            int[] bitratesMpeg2 = [0, 8, 16, 24, 32, 40, 48, 56, 64, 80, 96, 112, 128, 144, 160, 0];
            int kbps = version == 3 ? bitratesMpeg1Layer3[bitrateIndex] : bitratesMpeg2[bitrateIndex];
            if (kbps <= 0)
                continue;
            long audioBytes = length - (audioStart + i);
            return audioBytes > 0 ? TimeSpan.FromSeconds(audioBytes * 8d / (kbps * 1000d)) : null;
        }

        return null;
    }
}
