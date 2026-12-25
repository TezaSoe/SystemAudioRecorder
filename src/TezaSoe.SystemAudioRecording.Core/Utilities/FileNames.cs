using System.Globalization;
using System.Text;
using TezaSoe.SystemAudioRecording.Core.Models;

namespace TezaSoe.SystemAudioRecording.Core.Utilities;

public static class FormatInfo
{
    public static string Extension(RecordingFormat format) => format switch
    {
        RecordingFormat.Wav => ".wav",
        RecordingFormat.Mp3 => ".mp3",
        RecordingFormat.Opus => ".opus",
        _ => throw new ArgumentOutOfRangeException(nameof(format)),
    };

    public static string DisplayName(RecordingFormat format) => format switch
    {
        RecordingFormat.Wav => "WAV (48 kHz, 16-bit, lossless)",
        RecordingFormat.Mp3 => "MP3",
        RecordingFormat.Opus => "Opus",
        _ => format.ToString(),
    };

    /// <summary>Approximate stored size for one hour, using decimal megabytes and the selected bitrate.</summary>
    public static long ApproximateBytesPerHour(RecordingFormat format, int bitrateKbps)
    {
        const long secondsPerHour = 3600;
        return format == RecordingFormat.Wav
            ? secondsPerHour * AppConstants.SampleRate * AppConstants.Channels * (AppConstants.BitsPerSample / 8)
            : secondsPerHour * bitrateKbps * 1000L / 8L;
    }

    public static string ApproximateSizePerHourText(RecordingFormat format, int bitrateKbps)
    {
        double megabytes = ApproximateBytesPerHour(format, bitrateKbps) / 1_000_000d;
        return $"~{megabytes:0} MB per hour per file";
    }
}

public static class FileNames
{
    public static string BuildTimestamp(DateTimeOffset startedLocal) =>
        startedLocal.ToString("yyyy-MM-dd_HH-mm-ss", CultureInfo.InvariantCulture);

    public static string BuildBaseName(DateTimeOffset startedLocal, string sourceLabel)
    {
        string slug = Slugify(sourceLabel);
        if (slug.Length == 0)
            slug = "system";
        return BuildTimestamp(startedLocal) + "_" + slug;
    }

    public static string Slugify(string value)
    {
        var builder = new StringBuilder(value.Length);
        bool lastDash = false;
        foreach (char c in value.Trim().ToLowerInvariant())
        {
            if (char.IsLetterOrDigit(c))
            {
                builder.Append(c);
                lastDash = false;
            }
            else if (c is '-' or '_' or ' ' or '.')
            {
                if (!lastDash && builder.Length > 0)
                {
                    builder.Append('-');
                    lastDash = true;
                }
            }
        }

        return builder.ToString().Trim('-');
    }

    /// <summary>Returns a path that does not exist yet. Callers still create files with FileMode.CreateNew.</summary>
    public static string GetUniquePath(string directory, string baseName, string extension)
    {
        string candidate = Path.Combine(directory, baseName + extension);
        int suffix = 2;
        while (File.Exists(candidate) || File.Exists(candidate + ".part") || File.Exists(candidate + ".mixpart"))
        {
            candidate = Path.Combine(directory, $"{baseName}_{suffix}{extension}");
            suffix++;
        }

        return candidate;
    }

    public static bool IsValidFileName(string name)
    {
        if (string.IsNullOrWhiteSpace(name))
            return false;
        if (name is "." or "..")
            return false;
        if (name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
            return false;
        return Path.GetFileName(name) == name;
    }
}

public static class SourceKeys
{
    public static string ForSource(RecordingSourceKind kind, string? appId = null) => kind switch
    {
        RecordingSourceKind.System => "system",
        RecordingSourceKind.Microphone => "microphone",
        RecordingSourceKind.Application => "app-" + FileNames.Slugify(appId ?? "application"),
        _ => "source",
    };

    public static string LabelFor(RecordingSourceKind kind, string? appName = null) => kind switch
    {
        RecordingSourceKind.System => "system",
        RecordingSourceKind.Microphone => "microphone",
        RecordingSourceKind.Application => FileNames.Slugify(string.IsNullOrWhiteSpace(appName) ? "app" : appName),
        _ => "source",
    };
}
