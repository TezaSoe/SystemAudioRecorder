using System.Globalization;

namespace TezaSoe.SystemAudioRecording.Audio.MacOS;

/// <summary>
/// Optional file log enabled with the <c>SAR_DIAG_LOG</c> environment variable. It records
/// timestamps for start calls, the first audio block of each source, device changes and tap
/// recreate attempts. Messages carry metadata only, never audio content, and come from managed
/// worker and listener threads, never from a real-time audio callback.
/// </summary>
internal static class MacDiagnostics
{
    private static readonly object Gate = new();
    private static string? _path = Environment.GetEnvironmentVariable("SAR_DIAG_LOG");

    internal static bool Enabled => !string.IsNullOrWhiteSpace(Volatile.Read(ref _path));

    internal static string? LogPath => Volatile.Read(ref _path);

    internal static void ConfigureForTests(string? path) => Volatile.Write(ref _path, path);

    internal static void Log(string category, string message)
    {
        string? path = Volatile.Read(ref _path);
        if (string.IsNullOrWhiteSpace(path))
            return;
        try
        {
            string line = string.Create(CultureInfo.InvariantCulture,
                $"{DateTimeOffset.Now:yyyy-MM-dd'T'HH:mm:ss.fffzzz} [{category}] {message}{Environment.NewLine}");
            lock (Gate)
                File.AppendAllText(path, line);
        }
        catch
        {
            // Diagnostics must never disturb or end a recording.
        }
    }
}
