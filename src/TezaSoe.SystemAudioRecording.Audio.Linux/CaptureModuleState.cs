using System.Globalization;

namespace TezaSoe.SystemAudioRecording.Audio.Linux;

/// <summary>
/// Records the private null-sink modules loaded for single-app capture so that a crash or power loss does not
/// leave the user's audio routed to a sink that nobody will ever unload. The next launch reads this file and
/// removes the leftovers.
/// </summary>
public sealed class CaptureModuleState
{
    private readonly object _gate = new();

    public CaptureModuleState(string? path = null)
    {
        Path = string.IsNullOrWhiteSpace(path) ? DefaultPath() : path;
    }

    public string Path { get; }

    public static string DefaultPath()
    {
        string baseDir = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (string.IsNullOrWhiteSpace(baseDir))
            baseDir = System.IO.Path.GetTempPath();
        return System.IO.Path.Combine(baseDir, "SystemAudioRecording", "linux-capture-modules.txt");
    }

    public void Update(string? nullSink, string? originalSink, int nullModule, int loopbackModule)
    {
        lock (_gate)
        {
            if (nullSink is null && nullModule < 0 && loopbackModule < 0)
            {
                Clear();
                return;
            }

            try
            {
                string? directory = System.IO.Path.GetDirectoryName(Path);
                if (!string.IsNullOrEmpty(directory))
                    Directory.CreateDirectory(directory);
                string temp = Path + ".tmp";
                File.WriteAllLines(temp, BuildLines(nullSink, originalSink, nullModule, loopbackModule));
                File.Move(temp, Path, overwrite: true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Losing the cleanup hint must never break an active recording.
            }
        }
    }

    public void Clear()
    {
        lock (_gate)
        {
            try
            {
                if (File.Exists(Path))
                    File.Delete(Path);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
            }
        }
    }

    public static CaptureModuleState? TryRead(string path)
    {
        try
        {
            if (!File.Exists(path))
                return null;
            string? nullSink = null, originalSink = null;
            int nullModule = -1, loopModule = -1;
            foreach (string line in File.ReadAllLines(path))
            {
                int equals = line.IndexOf('=');
                if (equals <= 0)
                    continue;
                string key = line[..equals].Trim();
                string value = line[(equals + 1)..].Trim();
                switch (key)
                {
                    case "null_sink":
                        nullSink = value.Length > 0 ? value : null;
                        break;
                    case "original_sink":
                        originalSink = value.Length > 0 ? value : null;
                        break;
                    case "null_module":
                        int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out nullModule);
                        break;
                    case "loopback_module":
                        int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out loopModule);
                        break;
                }
            }

            if (nullSink is null && nullModule < 0 && loopModule < 0)
                return null;
            return new CaptureModuleState(path) { _pending = new Pending(nullSink, originalSink, nullModule, loopModule) };
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private Pending? _pending;

    public (string? NullSink, string? OriginalSink, int NullModule, int LoopbackModule) TakePending()
    {
        Pending? pending = _pending;
        _pending = null;
        return pending is null ? (null, null, -1, -1) : (pending.NullSink, pending.OriginalSink, pending.NullModule, pending.LoopbackModule);
    }

    private static IEnumerable<string> BuildLines(string? nullSink, string? originalSink, int nullModule, int loopbackModule)
    {
        yield return "null_sink=" + (nullSink ?? "");
        yield return "original_sink=" + (originalSink ?? "");
        yield return "null_module=" + nullModule.ToString(CultureInfo.InvariantCulture);
        yield return "loopback_module=" + loopbackModule.ToString(CultureInfo.InvariantCulture);
    }

    private sealed record Pending(string? NullSink, string? OriginalSink, int NullModule, int LoopbackModule);
}
