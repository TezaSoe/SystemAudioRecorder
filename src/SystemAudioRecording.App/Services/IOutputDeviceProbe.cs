using System.Diagnostics;
using System.Text.Json;

namespace SystemAudioRecording.App.Services;

public enum OutputDeviceKind
{
    Unknown,
    Speakers,
    Headphones,
}

public sealed record OutputDeviceInfo(string? Name, OutputDeviceKind Kind);

public interface IOutputDeviceProbe
{
    Task<OutputDeviceInfo> GetDefaultOutputAsync(CancellationToken cancellationToken = default);
}

public sealed class PlatformOutputDeviceProbe : IOutputDeviceProbe
{
    public async Task<OutputDeviceInfo> GetDefaultOutputAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            if (OperatingSystem.IsLinux())
                return await ProbeLinuxAsync(cancellationToken).ConfigureAwait(false);
            if (OperatingSystem.IsMacOS())
                return await ProbeMacOsAsync(cancellationToken).ConfigureAwait(false);
        }
        catch
        {
        }

        return new OutputDeviceInfo(null, OutputDeviceKind.Unknown);
    }

    private static async Task<OutputDeviceInfo> ProbeLinuxAsync(CancellationToken cancellationToken)
    {
        string? defaultSink = await RunAsync("pactl", "get-default-sink", cancellationToken).ConfigureAwait(false);
        string? sinks = await RunAsync("pactl", "list sinks", cancellationToken).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(sinks))
            return new OutputDeviceInfo(null, OutputDeviceKind.Unknown);

        defaultSink = defaultSink?.Trim();
        string? name = null;
        OutputDeviceKind kind = OutputDeviceKind.Unknown;

        foreach (string section in sinks.Split("Sink #", StringSplitOptions.RemoveEmptyEntries))
        {
            string? sectionName = FindLineValue(section, "Name:");
            if (string.IsNullOrWhiteSpace(sectionName))
                continue;
            if (!string.IsNullOrWhiteSpace(defaultSink) && sectionName != defaultSink)
                continue;

            name = FindLineValue(section, "Description:") ?? sectionName;
            string? activePort = FindLineValue(section, "Active Port:");
            string? icon = FindIconName(section);
            kind = Classify(activePort) ?? Classify(icon) ?? Classify(sectionName) ?? Classify(name) ?? OutputDeviceKind.Unknown;
            break;
        }

        return new OutputDeviceInfo(name, kind);
    }

    private static async Task<OutputDeviceInfo> ProbeMacOsAsync(CancellationToken cancellationToken)
    {
        string? json = await RunAsync("system_profiler", "-json SPAudioDataType", cancellationToken).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(json))
            return new OutputDeviceInfo(null, OutputDeviceKind.Unknown);

        using JsonDocument document = JsonDocument.Parse(json);
        if (!document.RootElement.TryGetProperty("SPAudioDataType", out JsonElement data) || data.ValueKind != JsonValueKind.Array)
            return new OutputDeviceInfo(null, OutputDeviceKind.Unknown);

        foreach (JsonElement controller in data.EnumerateArray())
        {
            if (!controller.TryGetProperty("_items", out JsonElement items) || items.ValueKind != JsonValueKind.Array)
                continue;
            foreach (JsonElement device in items.EnumerateArray())
            {
                if (!device.TryGetProperty("coreaudio_default_audio_output_device", out JsonElement marker))
                    continue;
                string? name = device.TryGetProperty("_name", out JsonElement nameElement) ? nameElement.GetString() : null;
                OutputDeviceKind kind = Classify(name) ?? OutputDeviceKind.Unknown;
                return new OutputDeviceInfo(name, kind);
            }
        }

        return new OutputDeviceInfo(null, OutputDeviceKind.Unknown);
    }

    private static OutputDeviceKind? Classify(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
            return null;
        if (text.Contains("headphone", StringComparison.OrdinalIgnoreCase)
            || text.Contains("headset", StringComparison.OrdinalIgnoreCase)
            || text.Contains("earbud", StringComparison.OrdinalIgnoreCase)
            || text.Contains("earphone", StringComparison.OrdinalIgnoreCase)
            || text.Contains("airpods", StringComparison.OrdinalIgnoreCase))
            return OutputDeviceKind.Headphones;
        if (text.Contains("audio-speakers", StringComparison.OrdinalIgnoreCase)
            || text.Contains("output-speaker", StringComparison.OrdinalIgnoreCase)
            || text.Contains("speaker", StringComparison.OrdinalIgnoreCase)
            || text.Contains("hdmi", StringComparison.OrdinalIgnoreCase))
            return OutputDeviceKind.Speakers;
        return null;
    }

    private static string? FindLineValue(string section, string prefix)
    {
        foreach (string rawLine in section.Split('\n'))
        {
            string line = rawLine.Trim();
            if (line.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                return line[prefix.Length..].Trim();
        }

        return null;
    }

    private static string? FindIconName(string section)
    {
        const string marker = "device.icon_name = \"";
        int index = section.IndexOf(marker, StringComparison.Ordinal);
        if (index < 0)
            return null;
        int start = index + marker.Length;
        int end = section.IndexOf('"', start);
        return end > start ? section[start..end] : null;
    }

    private static async Task<string?> RunAsync(string fileName, string arguments, CancellationToken cancellationToken)
    {
        try
        {
            using Process process = new()
            {
                StartInfo = new ProcessStartInfo(fileName, arguments)
                {
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    UseShellExecute = false,
                    CreateNoWindow = true,
                },
            };
            if (!process.Start())
                return null;
            Task<string> output = process.StandardOutput.ReadToEndAsync(cancellationToken);
            using CancellationTokenSource timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(TimeSpan.FromSeconds(4));
            try
            {
                await process.WaitForExitAsync(timeout.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                try { process.Kill(entireProcessTree: true); } catch { }
                return null;
            }

            return await output.ConfigureAwait(false);
        }
        catch
        {
            return null;
        }
    }
}
