using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace TezaSoe.SystemAudioRecording.Audio.Linux;

public sealed record PulseSinkInput(int Index, int Sink, string AppKey, string Name, string? ProcessName, int? ProcessId, bool Corked, int OwnerModule = -1);
public sealed record PulseSink(int Index, string Name, string Description, bool IsMonitor = false, string? ActivePort = null);

/// <summary>Thin wrapper over pactl. PulseAudio and PipeWire's pipewire-pulse both provide it.</summary>
public sealed class PulseClient
{
    public PulseClient(string pactlPath = "pactl")
    {
        PactlPath = pactlPath;
    }

    public string PactlPath { get; }

    public async Task<(int ExitCode, string StdOut, string StdErr)> RunPactlAsync(IReadOnlyList<string> arguments, int timeoutMilliseconds = 5_000, CancellationToken cancellationToken = default)
    {
        var startInfo = new ProcessStartInfo
        {
            FileName = PactlPath,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            RedirectStandardInput = false,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        foreach (string argument in arguments)
            startInfo.ArgumentList.Add(argument);

        using var process = new Process { StartInfo = startInfo };
        try
        {
            if (!process.Start())
                return (-1, "", "pactl could not be started.");
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            return (-1, "", ex.Message);
        }

        Task<string> stdout = process.StandardOutput.ReadToEndAsync(cancellationToken);
        Task<string> stderr = process.StandardError.ReadToEndAsync(cancellationToken);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(timeoutMilliseconds);
        try
        {
            await process.WaitForExitAsync(timeout.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            try { process.Kill(entireProcessTree: true); } catch { }
            if (cancellationToken.IsCancellationRequested)
                throw;
            return (-2, "", "pactl timed out.");
        }

        string output = await SafeAwait(stdout).ConfigureAwait(false);
        string error = await SafeAwait(stderr).ConfigureAwait(false);
        return (process.ExitCode, output, error);
    }

    private static async Task<string> SafeAwait(Task<string> task)
    {
        try { return await task.ConfigureAwait(false); }
        catch { return ""; }
    }

    public async Task<(bool Available, string? DefaultSink, string? DefaultSource)> GetInfoAsync(CancellationToken cancellationToken = default)
    {
        var result = await RunPactlAsync(["info"], cancellationToken: cancellationToken).ConfigureAwait(false);
        if (result.ExitCode != 0)
            return (false, null, null);
        return (true, ParseInfoValue(result.StdOut, "Default Sink"), ParseInfoValue(result.StdOut, "Default Source"));
    }

    public async Task<string?> GetDefaultSinkAsync(CancellationToken cancellationToken = default)
    {
        var result = await RunPactlAsync(["info"], cancellationToken: cancellationToken).ConfigureAwait(false);
        return ParseInfoValue(result.StdOut, "Default Sink");
    }

    public async Task<string?> GetDefaultSourceAsync(CancellationToken cancellationToken = default)
    {
        var result = await RunPactlAsync(["info"], cancellationToken: cancellationToken).ConfigureAwait(false);
        return ParseInfoValue(result.StdOut, "Default Source");
    }

    public async Task<string?> GetServerNameAsync(CancellationToken cancellationToken = default)
    {
        var result = await RunPactlAsync(["info"], cancellationToken: cancellationToken).ConfigureAwait(false);
        return result.ExitCode == 0 ? ParseInfoValue(result.StdOut, "Server Name") : null;
    }

    /// <summary>
    /// Legacy server-name heuristic retained for compatibility. Newer pipewire-pulse versions do
    /// support --monitor-stream, so capture decisions must use <see cref="ProbeMonitorStreamAsync"/>.
    /// </summary>
    public static bool SupportsMonitorStream(string? serverName)
    {
        if (string.IsNullOrWhiteSpace(serverName))
            return false;
        string name = serverName.Trim();
        return name.StartsWith("pulseaudio", StringComparison.OrdinalIgnoreCase) && !name.Contains("pipewire", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Short runtime check for direct per-application capture: run parec against the real
    /// sink-input with --monitor-stream and require one 20 ms chunk of audio before a timeout.
    /// A server that lacks monitor-stream support exits with an error, so the caller can fall back
    /// to the private null-sink path.
    /// </summary>
    public async Task<bool> ProbeMonitorStreamAsync(
        string parecPath,
        int sinkInputIndex,
        string monitorDevice,
        int timeoutMilliseconds = 1_000,
        CancellationToken cancellationToken = default)
    {
        const int probeBytes = 960 * 2 * 2;
        var startInfo = new ProcessStartInfo
        {
            FileName = parecPath,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            RedirectStandardInput = false,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        foreach (string argument in new[]
                 {
                     $"--device={monitorDevice}", $"--monitor-stream={sinkInputIndex}",
                     "--format=s16le", "--rate=48000", "--channels=2", "--raw",
                     "--latency-msec=20", "--client-name=SystemAudioRecording-Probe",
                 })
            startInfo.ArgumentList.Add(argument);

        using var process = new Process { StartInfo = startInfo };
        try
        {
            if (!process.Start())
                return false;
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            return false;
        }

        _ = process.StandardError.ReadToEndAsync(CancellationToken.None);
        var buffer = new byte[probeBytes];
        int total = 0;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(timeoutMilliseconds);
        try
        {
            while (total < probeBytes)
            {
                int read = await process.StandardOutput.BaseStream
                    .ReadAsync(buffer.AsMemory(total, probeBytes - total), timeout.Token)
                    .ConfigureAwait(false);
                if (read <= 0)
                    break;
                total += read;
            }
        }
        catch (OperationCanceledException)
        {
            if (cancellationToken.IsCancellationRequested)
                throw;
        }
        catch (IOException)
        {
        }
        finally
        {
            try
            {
                if (!process.HasExited)
                    process.Kill(entireProcessTree: true);
            }
            catch (InvalidOperationException)
            {
            }
            catch (System.ComponentModel.Win32Exception)
            {
            }
            try { await process.WaitForExitAsync(CancellationToken.None).ConfigureAwait(false); }
            catch (InvalidOperationException)
            {
            }
        }
        return total >= probeBytes;
    }

    public static string? ParseInfoValue(string info, string key)
    {
        foreach (string line in info.Split('\n'))
        {
            int colon = line.IndexOf(':');
            if (colon > 0 && line[..colon].Trim().Equals(key, StringComparison.OrdinalIgnoreCase))
                return line[(colon + 1)..].Trim();
        }

        return null;
    }

    /// <summary>Returns null when pactl failed; an empty list means the server answered with no streams.</summary>
    public async Task<IReadOnlyList<PulseSinkInput>?> ListSinkInputsAsync(CancellationToken cancellationToken = default)
    {
        var json = await RunPactlAsync(["-f", "json", "list", "sink-inputs"], cancellationToken: cancellationToken).ConfigureAwait(false);
        if (json.ExitCode == 0 && !string.IsNullOrWhiteSpace(json.StdOut))
        {
            try
            {
                using JsonDocument document = JsonDocument.Parse(json.StdOut);
                if (document.RootElement.ValueKind == JsonValueKind.Array)
                {
                    var inputs = new List<PulseSinkInput>();
                    foreach (JsonElement item in document.RootElement.EnumerateArray())
                    {
                        int index = GetInt(item, "index");
                        int sink = GetInt(item, "sink");
                        bool corked = item.TryGetProperty("corked", out JsonElement corkedElement) && corkedElement.ValueKind == JsonValueKind.True;
                        int ownerModule = GetInt(item, "owner_module");
                        string? appName = null, mediaName = null, processName = null;
                        int? pid = null;
                        if (item.TryGetProperty("properties", out JsonElement properties) && properties.ValueKind == JsonValueKind.Object)
                        {
                            appName = GetString(properties, "application.name");
                            mediaName = GetString(properties, "media.name");
                            processName = GetString(properties, "application.process.binary");
                            string? pidText = GetString(properties, "application.process.id");
                            if (int.TryParse(pidText, NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsedPid))
                                pid = parsedPid;
                        }

                        string key = !string.IsNullOrWhiteSpace(appName) ? appName! : !string.IsNullOrWhiteSpace(mediaName) ? mediaName! : processName ?? "unknown";
                        string name = !string.IsNullOrWhiteSpace(appName) ? appName! : !string.IsNullOrWhiteSpace(mediaName) ? mediaName! : processName ?? "Unknown application";
                        inputs.Add(new PulseSinkInput(index, sink, key, name, processName, pid, corked, ownerModule));
                    }

                    return inputs;
                }
            }
            catch (JsonException)
            {
                // Older pactl builds may not support -f json; fall through to text parsing.
            }
        }

        var text = await RunPactlAsync(["list", "sink-inputs"], cancellationToken: cancellationToken).ConfigureAwait(false);
        return text.ExitCode == 0 ? ParseSinkInputsText(text.StdOut) : null;
    }

    /// <summary>Fallback parser for pactl's human-readable output.</summary>
    public static IReadOnlyList<PulseSinkInput> ParseSinkInputsText(string text)
    {
        var inputs = new List<PulseSinkInput>();
        int index = -1, sink = -1, ownerModule = -1;
        string? appName = null, mediaName = null, processName = null;
        int? pid = null;
        bool corked = false;

        void Flush()
        {
            if (index < 0)
                return;
            string key = !string.IsNullOrWhiteSpace(appName) ? appName! : !string.IsNullOrWhiteSpace(mediaName) ? mediaName! : processName ?? "unknown";
            string name = !string.IsNullOrWhiteSpace(appName) ? appName! : !string.IsNullOrWhiteSpace(mediaName) ? mediaName! : processName ?? "Unknown application";
            inputs.Add(new PulseSinkInput(index, sink, key, name, processName, pid, corked, ownerModule));
            index = -1; sink = -1; ownerModule = -1; appName = null; mediaName = null; processName = null; pid = null; corked = false;
        }

        foreach (string rawLine in text.Split('\n'))
        {
            string line = rawLine.Trim();
            Match header = Regex.Match(line, @"^Sink Input #(\d+)$");
            if (header.Success)
            {
                Flush();
                index = int.Parse(header.Groups[1].Value, CultureInfo.InvariantCulture);
                continue;
            }

            if (index < 0)
                continue;
            if (line.StartsWith("Sink:", StringComparison.Ordinal))
                int.TryParse(line[5..].Trim(), out sink);
            else if (line.StartsWith("Owner Module:", StringComparison.Ordinal))
                int.TryParse(line["Owner Module:".Length..].Trim(), out ownerModule);
            else if (line.StartsWith("Corked:", StringComparison.Ordinal))
                corked = line.Contains("yes", StringComparison.OrdinalIgnoreCase);
            else if (line.StartsWith("application.name = ", StringComparison.Ordinal))
                appName = Unquote(line["application.name = ".Length..]);
            else if (line.StartsWith("media.name = ", StringComparison.Ordinal))
                mediaName = Unquote(line["media.name = ".Length..]);
            else if (line.StartsWith("application.process.binary = ", StringComparison.Ordinal))
                processName = Unquote(line["application.process.binary = ".Length..]);
            else if (line.StartsWith("application.process.id = ", StringComparison.Ordinal))
            {
                if (int.TryParse(Unquote(line["application.process.id = ".Length..]), out int parsed))
                    pid = parsed;
            }
        }

        Flush();
        return inputs;
    }

    /// <summary>Returns null when pactl failed; an empty list means the server answered with no sinks.</summary>
    public async Task<IReadOnlyList<PulseSink>?> ListSinksAsync(CancellationToken cancellationToken = default)
    {
        var json = await RunPactlAsync(["-f", "json", "list", "sinks"], cancellationToken: cancellationToken).ConfigureAwait(false);
        if (json.ExitCode == 0 && !string.IsNullOrWhiteSpace(json.StdOut))
        {
            try
            {
                using JsonDocument document = JsonDocument.Parse(json.StdOut);
                if (document.RootElement.ValueKind == JsonValueKind.Array)
                {
                    var sinks = new List<PulseSink>();
                    foreach (JsonElement item in document.RootElement.EnumerateArray())
                    {
                        int index = GetInt(item, "index");
                        string name = GetString(item, "name") ?? "";
                        string description = GetString(item, "description") ?? name;
                        string? activePort = GetString(item, "active_port");
                        if (name.Length > 0)
                            sinks.Add(new PulseSink(index, name, description, false, activePort));
                    }

                    return sinks;
                }
            }
            catch (JsonException)
            {
            }
        }

        var shortList = await RunPactlAsync(["list", "short", "sinks"], cancellationToken: cancellationToken).ConfigureAwait(false);
        if (shortList.ExitCode != 0)
            return null;
        var fallback = new List<PulseSink>();
        foreach (string line in shortList.StdOut.Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            string[] parts = line.Split('\t');
            if (parts.Length >= 2 && int.TryParse(parts[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out int idx))
                fallback.Add(new PulseSink(idx, parts[1], parts[1]));
        }

        return fallback;
    }

    /// <summary>Returns null when pactl failed; an empty list means no capture sources exist.</summary>
    public async Task<IReadOnlyList<PulseSink>?> ListMicrophoneSourcesAsync(CancellationToken cancellationToken = default)
    {
        var json = await RunPactlAsync(["-f", "json", "list", "sources"], cancellationToken: cancellationToken).ConfigureAwait(false);
        if (json.ExitCode == 0 && !string.IsNullOrWhiteSpace(json.StdOut))
        {
            try
            {
                using JsonDocument document = JsonDocument.Parse(json.StdOut);
                if (document.RootElement.ValueKind == JsonValueKind.Array)
                {
                    var sources = new List<PulseSink>();
                    foreach (JsonElement item in document.RootElement.EnumerateArray())
                    {
                        string name = GetString(item, "name") ?? "";
                        string description = GetString(item, "description") ?? name;
                        bool monitor = name.EndsWith(".monitor", StringComparison.Ordinal) ||
                                       (item.TryGetProperty("monitor_of_sink", out JsonElement monitorOf) && monitorOf.ValueKind == JsonValueKind.Number && monitorOf.GetInt32() >= 0);
                        if (!monitor && name.Length > 0)
                            sources.Add(new PulseSink(GetInt(item, "index"), name, description, false));
                    }

                    return sources;
                }
            }
            catch (JsonException)
            {
            }
        }

        var shortList = await RunPactlAsync(["list", "short", "sources"], cancellationToken: cancellationToken).ConfigureAwait(false);
        if (shortList.ExitCode != 0)
            return null;
        var fallback = new List<PulseSink>();
        foreach (string line in shortList.StdOut.Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            string[] parts = line.Split('\t');
            if (parts.Length >= 2 && !parts[1].EndsWith(".monitor", StringComparison.Ordinal) && int.TryParse(parts[0], out int idx))
                fallback.Add(new PulseSink(idx, parts[1], parts[1]));
        }

        return fallback;
    }

    public async Task<int> LoadModuleAsync(string module, string arguments, CancellationToken cancellationToken = default)
    {
        var result = await RunPactlAsync(["load-module", module, arguments], cancellationToken: cancellationToken).ConfigureAwait(false);
        if (result.ExitCode != 0 || !int.TryParse(result.StdOut.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int moduleIndex))
            throw new InvalidOperationException($"pactl load-module {module} failed: {result.StdErr.Trim()}");
        return moduleIndex;
    }

    /// <summary>Returns the arguments of a loaded module, or null when the index is not a loaded module.</summary>
    public async Task<string?> GetModuleArgumentsAsync(int moduleIndex, CancellationToken cancellationToken = default)
    {
        if (moduleIndex < 0)
            return null;
        var result = await RunPactlAsync(["list", "modules"], cancellationToken: cancellationToken).ConfigureAwait(false);
        if (result.ExitCode != 0)
            return null;
        return ParseModuleArguments(result.StdOut, moduleIndex);
    }

    /// <summary>
    /// Lists loaded modules as (index, arguments). Returns null when the server could not be queried
    /// or reported no module blocks at all (then module ownership cannot be verified).
    /// </summary>
    public async Task<IReadOnlyList<(int Index, string Arguments)>?> ListModulesAsync(CancellationToken cancellationToken = default)
    {
        var result = await RunPactlAsync(["list", "modules"], cancellationToken: cancellationToken).ConfigureAwait(false);
        if (result.ExitCode != 0)
            return null;
        return ParseModules(result.StdOut);
    }

    public static IReadOnlyList<(int Index, string Arguments)>? ParseModules(string pactlListModulesOutput)
    {
        var modules = new List<(int Index, string Arguments)>();
        string? pendingHeader = null;
        int pendingIndex = -1;
        bool sawHeader = false;
        foreach (string rawLine in pactlListModulesOutput.Split('\n'))
        {
            string line = rawLine.TrimEnd('\r');
            if (line.StartsWith("Module #", StringComparison.Ordinal) || line.StartsWith("Module/Index:", StringComparison.Ordinal) || line.StartsWith("Module:", StringComparison.Ordinal))
            {
                if (sawHeader && pendingIndex >= 0)
                    modules.Add((pendingIndex, ""));
                sawHeader = true;
                pendingHeader = line;
                pendingIndex = ParseModuleIndex(line);
            }
            else if (pendingIndex >= 0 && line.TrimStart().StartsWith("Argument:", StringComparison.Ordinal))
            {
                modules.Add((pendingIndex, line.TrimStart()["Argument:".Length..].Trim()));
                pendingIndex = -1;
                pendingHeader = null;
            }
        }
        if (pendingHeader is not null && pendingIndex >= 0)
            modules.Add((pendingIndex, ""));
        return sawHeader ? modules : null;
    }

    public static string? ParseModuleArguments(string pactlListModulesOutput, int moduleIndex)
    {
        // pactl list modules prints blocks like:
        // Module #12
        //   Name: module-null-sink
        //   Argument: sink_name=sar_capture_abc ...
        string? block = null;
        foreach (string line in pactlListModulesOutput.Split('\n'))
        {
            if (line.StartsWith("Module #", StringComparison.Ordinal))
                block = line;
            else if (line.StartsWith("Module/Index:", StringComparison.Ordinal) || line.StartsWith("Module:", StringComparison.Ordinal))
                block = line;
            if (block is null)
                continue;
            if (line.TrimStart().StartsWith("Argument:", StringComparison.Ordinal))
            {
                int headerIndex = ParseModuleIndex(block);
                if (headerIndex == moduleIndex)
                    return line.TrimStart()["Argument:".Length..].Trim();
            }
        }
        return null;
    }

    private static int ParseModuleIndex(string headerLine)
    {
        int hash = headerLine.IndexOf('#');
        if (hash >= 0 && int.TryParse(headerLine[(hash + 1)..].TrimEnd(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int index))
            return index;
        int colon = headerLine.IndexOf(':');
        if (colon >= 0 && int.TryParse(headerLine[(colon + 1)..].Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out index))
            return index;
        return -1;
    }

    public async Task UnloadModuleAsync(int moduleIndex, CancellationToken cancellationToken = default)
    {
        if (moduleIndex < 0)
            return;
        await RunPactlAsync(["unload-module", moduleIndex.ToString(CultureInfo.InvariantCulture)], cancellationToken: cancellationToken).ConfigureAwait(false);
    }

    public async Task<bool> MoveSinkInputAsync(int sinkInput, string sinkName, CancellationToken cancellationToken = default)
    {
        var result = await RunPactlAsync(["move-sink-input", sinkInput.ToString(CultureInfo.InvariantCulture), sinkName], cancellationToken: cancellationToken).ConfigureAwait(false);
        return result.ExitCode == 0;
    }

    public async Task MoveSinkInputsToDefaultAsync(string fromSinkName, string targetSinkName, CancellationToken cancellationToken = default)
    {
        var sinks = await ListSinksAsync(cancellationToken).ConfigureAwait(false);
        int fromIndex = sinks?.FirstOrDefault(s => s.Name == fromSinkName)?.Index ?? -1;
        if (fromIndex < 0)
            return;
        var inputs = await ListSinkInputsAsync(cancellationToken).ConfigureAwait(false);
        if (inputs is null)
            return;
        foreach (PulseSinkInput input in inputs.Where(i => i.Sink == fromIndex))
            await MoveSinkInputAsync(input.Index, targetSinkName, cancellationToken).ConfigureAwait(false);
    }

    private static int GetInt(JsonElement item, string name)
    {
        if (!item.TryGetProperty(name, out JsonElement value))
            return -1;
        if (value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out int result))
            return result;
        if (value.ValueKind == JsonValueKind.String
            && int.TryParse(value.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsed))
            return parsed;
        return -1;
    }

    private static string? GetString(JsonElement item, string name) =>
        item.TryGetProperty(name, out JsonElement value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static string Unquote(string text)
    {
        text = text.Trim();
        if (text.Length >= 2 && text[0] == '"' && text[^1] == '"')
            text = text[1..^1].Replace("\\\"", "\"").Replace("\\\\", "\\");
        return text;
    }
}
