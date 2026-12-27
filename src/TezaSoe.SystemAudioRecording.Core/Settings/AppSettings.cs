using System.Text.Json;
using System.Text.Json.Serialization;
using TezaSoe.SystemAudioRecording.Core.Models;
using TezaSoe.SystemAudioRecording.Core.Utilities;

namespace TezaSoe.SystemAudioRecording.Core.Settings;

public sealed class AppSettings
{
    public string? SaveFolder { get; set; }
    public RecordingFormat Format { get; set; } = RecordingFormat.Wav;
    public int Mp3BitrateKbps { get; set; } = AppConstants.DefaultMp3BitrateKbps;
    public int OpusBitrateKbps { get; set; } = AppConstants.DefaultOpusBitrateKbps;
    public OutputMode OutputMode { get; set; } = OutputMode.Separate;
    public CaptureScope DefaultScope { get; set; } = CaptureScope.System;
    public bool DefaultScopeNone { get; set; }
    public SpeakerCaptureMode SpeakerCaptureMode { get; set; } = SpeakerCaptureMode.SystemAudio;
    public string? DefaultApplicationId { get; set; }
    public string? DefaultApplicationName { get; set; }
    public bool MicrophoneEnabled { get; set; } = true;
    public string? DefaultMicrophoneId { get; set; }
    public bool ConsentAcknowledged { get; set; }
    public int SelectedTab { get; set; }

    [JsonIgnore]
    public string DefaultSaveFolder => KnownFolders.GetDownloadsFolder();

    public string GetEffectiveSaveFolder()
    {
        string folder = string.IsNullOrWhiteSpace(SaveFolder) ? KnownFolders.GetDownloadsFolder() : SaveFolder;
        folder = Environment.ExpandEnvironmentVariables(folder).Trim();
        string trimmed = folder.TrimEnd('/', '\\');
        if (trimmed.Length == 0 && folder.Length > 0)
            trimmed = folder[..1];
        return trimmed.Length == 0 ? folder : trimmed;
    }

    public AppSettings Normalize()
    {
        if (!Enum.IsDefined(Format))
            Format = RecordingFormat.Wav;
        if (!Enum.IsDefined(OutputMode))
            OutputMode = OutputMode.Separate;
        if (!Enum.IsDefined(DefaultScope))
            DefaultScope = CaptureScope.System;
        if (!Enum.IsDefined(SpeakerCaptureMode))
            SpeakerCaptureMode = SpeakerCaptureMode.SystemAudio;
        Mp3BitrateKbps = Math.Clamp(Mp3BitrateKbps, AppConstants.MinimumMp3BitrateKbps, AppConstants.MaximumMp3BitrateKbps);
        OpusBitrateKbps = Math.Clamp(OpusBitrateKbps, 24, 256);
        if (string.IsNullOrWhiteSpace(SaveFolder))
            SaveFolder = null;
        return this;
    }

    public AppSettings Clone() => (AppSettings)MemberwiseClone();
}

public sealed class SettingsStore
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() },
    };

    public SettingsStore(string? settingsPath = null)
    {
        SettingsPath = settingsPath ?? GetDefaultSettingsPath();
    }

    public string SettingsPath { get; }

    public static string GetDefaultSettingsPath()
    {
        string root;
        if (OperatingSystem.IsWindows())
            root = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        else if (OperatingSystem.IsMacOS())
            root = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Library", "Application Support");
        else
        {
            string? xdg = Environment.GetEnvironmentVariable("XDG_CONFIG_HOME");
            root = string.IsNullOrWhiteSpace(xdg)
                ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".config")
                : xdg;
        }

        string folder = Path.Combine(root, "SystemAudioRecording");
        if (!OperatingSystem.IsWindows() && !OperatingSystem.IsMacOS())
            folder = Path.Combine(root, "system-audio-recording");
        return Path.Combine(folder, "settings.json");
    }

    public AppSettings Load()
    {
        try
        {
            if (!File.Exists(SettingsPath))
                return new AppSettings().Normalize();
            string json = File.ReadAllText(SettingsPath);
            AppSettings? loaded = JsonSerializer.Deserialize<AppSettings>(json, JsonOptions);
            return (loaded ?? new AppSettings()).Normalize();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or NotSupportedException)
        {
            return new AppSettings().Normalize();
        }
    }

    public void Save(AppSettings settings)
    {
        settings.Normalize();
        string? directory = Path.GetDirectoryName(SettingsPath);
        if (!string.IsNullOrEmpty(directory))
            Directory.CreateDirectory(directory);
        string temp = SettingsPath + ".tmp";
        File.WriteAllText(temp, JsonSerializer.Serialize(settings, JsonOptions));
        File.Move(temp, SettingsPath, overwrite: true);
    }
}
