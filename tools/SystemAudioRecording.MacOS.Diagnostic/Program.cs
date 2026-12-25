using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using TezaSoe.SystemAudioRecording.Audio.MacOS;
using TezaSoe.SystemAudioRecording.Core.Audio;
using TezaSoe.SystemAudioRecording.Core.Models;

namespace SystemAudioRecording.MacOS.Diagnostic;

/// <summary>
/// Command-line macOS capture check shipped as a signed .app so it gets its own Info.plist privacy
/// usage strings. It lists playing apps and microphones, records a few seconds from each capture
/// path (whole system, one app, microphone) to WAV files, and prints level statistics.
/// </summary>
internal static class Program
{
    private static async Task<int> Main(string[] args)
    {
        Options options;
        try
        {
            options = Options.Parse(args);
        }
        catch (ArgumentException ex)
        {
            Console.Error.WriteLine(ex.Message);
            Console.Error.WriteLine();
            PrintUsage();
            return 2;
        }
        if (options.ShowHelp)
        {
            PrintUsage();
            return 0;
        }

        Console.WriteLine("System Audio Recorder Diagnostic — macOS capture diagnostic");
        Console.WriteLine($"OS: {RuntimeInformation.OSDescription} ({RuntimeInformation.ProcessArchitecture})");
        Console.WriteLine($"Application name: {TezaSoe.SystemAudioRecording.Core.AppConstants.Name}");

        bool loaded = MacAudioNative.TryLoad(out string? loadError);
        Console.WriteLine(loaded
            ? $"Native helper: loaded from {MacAudioNative.ResolvedPath}"
            : $"Native helper: NOT loaded ({loadError})");

        var backend = new MacOsAudioCaptureBackend();
        BackendAvailability availability = backend.Availability;
        Console.WriteLine($"Backend availability: {(availability.IsSupported ? "supported" : "not supported")}" +
                          (availability.Reason is null ? "" : $" — {availability.Reason}"));

        if (!availability.IsSupported)
        {
            Console.WriteLine("Cannot continue: capture is not available on this machine.");
            return 1;
        }

        Console.WriteLine($"System audio capture (tap) API: {(MacAudioNative.TapSupported() ? "present" : "missing")}");
        Console.WriteLine($"System audio recording permission (preflight): {DescribePermission(MacAudioNative.AudioCapturePreflight())}");
        Console.WriteLine($"Microphone permission: {DescribePermission(MacAudioNative.MicrophoneAuthorization())}");
        Console.WriteLine($"Default output device UID: {MacAudioNative.DefaultOutputUid() ?? "(none)"}");
        Console.WriteLine();

        var request = new AudioCaptureRequest(Guid.NewGuid().ToString("N"), "diagnostic");

        IReadOnlyList<AudioAppInfo> apps = await backend.GetActiveAppsAsync();
        Console.WriteLine($"Apps playing audio ({apps.Count}):");
        if (apps.Count == 0)
            Console.WriteLine("  (none)");
        foreach (AudioAppInfo app in apps)
        {
            string pid = app.ProcessId is int p ? $"pid {p}" : "no pid";
            string detail = app.Detail is null ? "" : $" — {app.Detail}";
            Console.WriteLine($"  {app.Name} [{app.Id}, {pid}, process: {app.ProcessName ?? "?"}]{detail}");
        }
        Console.WriteLine();

        IReadOnlyList<AudioDeviceInfo> microphones = await backend.GetMicrophonesAsync();
        Console.WriteLine($"Input devices ({microphones.Count}):");
        if (microphones.Count == 0)
            Console.WriteLine("  (none)");
        foreach (AudioDeviceInfo microphone in microphones)
            Console.WriteLine($"  {microphone.Name} [{microphone.Id}]{(microphone.IsDefault ? " (default)" : "")}");

        if (options.ListOnly)
            return 0;

        Console.WriteLine();
        Directory.CreateDirectory(options.OutputDirectory);
        Console.WriteLine($"Output folder: {Path.GetFullPath(options.OutputDirectory)}");
        Console.WriteLine($"Recording {options.Seconds} seconds per source. Play audio or speak into the microphone now.");
        Console.WriteLine();

        int failures = 0;
        var results = new List<CaptureResult>();

        if (!options.SkipSystem)
        {
            results.Add(await CaptureAsync("system audio", options, () => backend.CreateSystemSourceAsync(request)));
        }

        if (!options.SkipApp)
        {
            AudioAppInfo? app = options.AppId is not null
                ? apps.FirstOrDefault(a => string.Equals(a.Id, options.AppId, StringComparison.Ordinal))
                : apps.FirstOrDefault();
            if (options.AppId is not null && app is null)
            {
                Console.WriteLine($"[skip] app '{options.AppId}' is not in the list of apps playing audio.");
            }
            else if (app is null)
            {
                Console.WriteLine("[skip] no app is playing audio; start playback to test single-app capture (or pass --app <id>).");
            }
            else
            {
                string appId = app.Id;
                results.Add(await CaptureAsync($"app '{app.Name}' ({appId})", options,
                    () => backend.CreateApplicationSourceAsync(appId, request)));
            }
        }

        if (!options.SkipMicrophone)
        {
            string? deviceId = options.MicrophoneId ?? microphones.FirstOrDefault(m => m.IsDefault)?.Id ?? microphones.FirstOrDefault()?.Id;
            results.Add(await CaptureAsync($"microphone '{deviceId ?? "default"}'", options,
                () => backend.CreateMicrophoneSourceAsync(deviceId, request)));
        }

        Console.WriteLine();
        Console.WriteLine("Summary:");
        foreach (CaptureResult result in results)
        {
            Console.WriteLine($"  {result.SourceName}: {(result.Succeeded ? "OK" : "FAILED")} — {result.Summary}");
            if (!result.Succeeded)
                failures++;
        }
        return failures == 0 ? 0 : 1;
    }

    private static async Task<CaptureResult> CaptureAsync(string label, Options options, Func<Task<IAudioSource>> create)
    {
        Console.WriteLine($"== {label} ==");
        IAudioSource source;
        try
        {
            source = await create();
        }
        catch (Exception ex) when (ex is CaptureUnavailableException or InvalidOperationException or IOException)
        {
            Console.WriteLine($"  could not start: {ex.Message}");
            return new CaptureResult(label, false, ex.Message);
        }

        string fileName = Sanitize(label) + ".wav";
        string path = Path.Combine(options.OutputDirectory, fileName);
        var faults = new List<SourceFault>();
        source.Faulted += fault =>
        {
            lock (faults)
                faults.Add(fault);
        };

        try
        {
            using (source)
            using (var sink = new DiagnosticWavSink(path))
            {
                source.Start(sink);
                Console.WriteLine($"  capturing {source.DisplayName} at {source.Format.SampleRate} Hz, {source.Format.Channels} ch for {options.Seconds}s ...");
                await Task.Delay(TimeSpan.FromSeconds(options.Seconds));
                source.Stop();
                sink.Finish();
                SinkStats stats = sink.Stats;
                lock (faults)
                {
                    foreach (SourceFault fault in faults)
                    {
                        string terminalTag = fault.IsTerminal ? "terminal " : "";
                        Console.WriteLine($"  [{terminalTag}{fault.Kind}] {fault.Message}");
                    }
                }
                string summary = $"{stats.Frames} frames ({stats.DurationSeconds:0.00}s), peak {stats.PeakDbfs}, non-silent {stats.NonSilentPercent:0.0}%, " +
                                 $"drift/gaps {stats.GapFrames} frames, dropped {sink.DroppedFrames} frames -> {Path.GetFullPath(path)}";
                Console.WriteLine($"  result: {summary}");
                bool terminal = faults.Any(f => f.IsTerminal);
                bool ok = !terminal && stats.Frames > 0 && stats.Peak > 0.00001f;
                if (!ok)
                    Console.WriteLine("  WARNING: captured audio is silent or missing. Check that something is playing, permission is granted in System Settings, and the content is not DRM-protected.");
                Console.WriteLine();
                return new CaptureResult(label, ok, summary);
            }
        }
        catch (Exception ex)
        {
            Console.WriteLine($"  failed: {ex.Message}");
            return new CaptureResult(label, false, ex.Message);
        }
    }

    private static string DescribePermission(MacCapturePermission permission) => permission switch
    {
        MacCapturePermission.Authorized => "authorized",
        MacCapturePermission.Denied => "denied (open System Settings > Privacy & Security and allow it)",
        MacCapturePermission.Undetermined => "not determined (macOS will ask on first capture)",
        _ => "unknown",
    };

    private static string Sanitize(string value)
    {
        var builder = new StringBuilder(value.Length);
        foreach (char c in value)
            builder.Append(char.IsLetterOrDigit(c) ? char.ToLowerInvariant(c) : '-');
        string text = builder.ToString().Trim('-');
        while (text.Contains("--", StringComparison.Ordinal))
            text = text.Replace("--", "-");
        return text.Length == 0 ? "capture" : text;
    }

    private static void PrintUsage()
    {
        Console.WriteLine("""
            Usage: SystemAudioRecording.MacOS.Diagnostic [options]

              --list                List playing apps, input devices and permission state, then exit.
              --app <id>            Capture this app id (from the list) instead of the first playing app.
              --microphone <id>     Capture this input device id instead of the default microphone.
              --seconds <n>         Seconds to record per source (default 5, range 1-60).
              --output <dir>        Folder for WAV files (default ./macos-diagnostic-output).
              --no-system           Skip whole-system capture.
              --no-app              Skip single-app capture.
              --no-mic              Skip microphone capture.
              --help                Show this help.
            """);
    }

    private sealed record CaptureResult(string SourceName, bool Succeeded, string Summary);

    private sealed class Options
    {
        public bool ListOnly { get; private set; }
        public bool ShowHelp { get; private set; }
        public string? AppId { get; private set; }
        public string? MicrophoneId { get; private set; }
        public int Seconds { get; private set; } = 5;
        public string OutputDirectory { get; private set; } = "macos-diagnostic-output";
        public bool SkipSystem { get; private set; }
        public bool SkipApp { get; private set; }
        public bool SkipMicrophone { get; private set; }

        public static Options Parse(string[] args)
        {
            var options = new Options();
            for (int i = 0; i < args.Length; i++)
            {
                string arg = args[i];
                string? NextValue()
                {
                    if (i + 1 >= args.Length)
                        throw new ArgumentException($"Missing value for {arg}");
                    return args[++i];
                }
                switch (arg)
                {
                    case "--list":
                        options.ListOnly = true;
                        break;
                    case "--help":
                    case "-h":
                        options.ShowHelp = true;
                        break;
                    case "--app":
                        options.AppId = NextValue();
                        break;
                    case "--microphone":
                        options.MicrophoneId = NextValue();
                        break;
                    case "--seconds":
                        if (!int.TryParse(NextValue(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int seconds) || seconds is < 1 or > 60)
                            throw new ArgumentException("--seconds must be a whole number between 1 and 60.");
                        options.Seconds = seconds;
                        break;
                    case "--output":
                        options.OutputDirectory = NextValue() ?? options.OutputDirectory;
                        break;
                    case "--no-system":
                        options.SkipSystem = true;
                        break;
                    case "--no-app":
                        options.SkipApp = true;
                        break;
                    case "--no-mic":
                        options.SkipMicrophone = true;
                        break;
                    default:
                        throw new ArgumentException($"Unknown option: {arg}");
                }
            }
            return options;
        }
    }
}
