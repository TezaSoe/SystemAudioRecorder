using System.Diagnostics;
using Avalonia.Controls;
using Avalonia.Platform.Storage;

namespace SystemAudioRecorder.App.Services;

public interface IAppShell
{
    bool SupportsSystemSettings { get; }
    void OpenFolder(string path);
    void OpenSystemSettings(bool microphone);
    void OpenFile(string path);
    void OpenUrl(string url);
    Task<string?> PickFolderAsync(string? startFolder);
    Task<IReadOnlyList<string>> PickFilesAsync(string? startFolder);
}

public sealed class DesktopAppShell : IAppShell
{
    private readonly Func<TopLevel?> _getTopLevel;

    public DesktopAppShell(Func<TopLevel?>? getTopLevel = null)
    {
        _getTopLevel = getTopLevel ?? (() => null);
    }

    public bool SupportsSystemSettings => OperatingSystem.IsMacOS();

    public void OpenFolder(string path)
    {
        try
        {
            if (OperatingSystem.IsWindows())
                Process.Start(new ProcessStartInfo("explorer.exe", $"\"{path}\"") { UseShellExecute = true });
            else if (OperatingSystem.IsMacOS())
                Process.Start(new ProcessStartInfo("open", $"\"{path}\"") { UseShellExecute = false });
            else
                Process.Start(new ProcessStartInfo("xdg-open", $"\"{path}\"") { UseShellExecute = false });
        }
        catch
        {
        }
    }

    public void OpenFile(string path)
    {
        try
        {
            if (OperatingSystem.IsWindows())
                Process.Start(new ProcessStartInfo(path) { UseShellExecute = true });
            else if (OperatingSystem.IsMacOS())
                Process.Start(new ProcessStartInfo("open", $"\"{path}\"") { UseShellExecute = false });
            else
                Process.Start(new ProcessStartInfo("xdg-open", $"\"{path}\"") { UseShellExecute = false });
        }
        catch
        {
        }
    }

    public void OpenUrl(string url)
    {
        try
        {
            if (OperatingSystem.IsWindows())
                Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
            else if (OperatingSystem.IsMacOS())
                Process.Start(new ProcessStartInfo("open", $"\"{url}\"") { UseShellExecute = false });
            else
                Process.Start(new ProcessStartInfo("xdg-open", $"\"{url}\"") { UseShellExecute = false });
        }
        catch
        {
        }
    }

    public async Task<string?> PickFolderAsync(string? startFolder)
    {
        TopLevel? topLevel = _getTopLevel();
        if (topLevel is null)
            return null;
        try
        {
            IStorageFolder? start = null;
            if (!string.IsNullOrWhiteSpace(startFolder) && Directory.Exists(startFolder))
                start = await topLevel.StorageProvider.TryGetFolderFromPathAsync(startFolder).ConfigureAwait(true);
            IReadOnlyList<IStorageFolder> picked = await topLevel.StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions
            {
                Title = "Choose save folder",
                AllowMultiple = false,
                SuggestedStartLocation = start,
            }).ConfigureAwait(true);
            return picked.Count > 0 ? picked[0].TryGetLocalPath() : null;
        }
        catch
        {
            return null;
        }
    }

    public async Task<IReadOnlyList<string>> PickFilesAsync(string? startFolder)
    {
        TopLevel? topLevel = _getTopLevel();
        if (topLevel is null)
            return [];
        try
        {
            IStorageFolder? start = null;
            if (!string.IsNullOrWhiteSpace(startFolder) && Directory.Exists(startFolder))
                start = await topLevel.StorageProvider.TryGetFolderFromPathAsync(startFolder).ConfigureAwait(true);
            IReadOnlyList<IStorageFile> picked = await topLevel.StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
            {
                Title = "Add audio files",
                AllowMultiple = true,
                SuggestedStartLocation = start,
                FileTypeFilter = [new FilePickerFileType("Audio files") { Patterns = ["*.wav", "*.mp3", "*.opus", "*.ogg", "*.m4a", "*.aac", "*.flac"] }],
            }).ConfigureAwait(true);
            var paths = new List<string>();
            foreach (IStorageFile file in picked)
            {
                string? path = file.TryGetLocalPath();
                if (!string.IsNullOrWhiteSpace(path))
                    paths.Add(path);
            }

            return paths;
        }
        catch
        {
            return [];
        }
    }

    public void OpenSystemSettings(bool microphone)
    {
        if (!OperatingSystem.IsMacOS())
            return;

        string uri;
        if (OperatingSystem.IsMacOSVersionAtLeast(13))
            uri = microphone
                ? TezaSoe.SystemAudioRecording.Audio.MacOS.MacPermissionLinks.MicrophoneVenturaAndLaterUri
                : TezaSoe.SystemAudioRecording.Audio.MacOS.MacPermissionLinks.AudioCaptureVenturaAndLaterUri;
        else
            uri = microphone
                ? TezaSoe.SystemAudioRecording.Audio.MacOS.MacPermissionLinks.MicrophoneLegacyUri
                : TezaSoe.SystemAudioRecording.Audio.MacOS.MacPermissionLinks.AudioCaptureLegacyUri;

        try
        {
            Process.Start(new ProcessStartInfo("open", $"\"{uri}\"") { UseShellExecute = false });
        }
        catch
        {
        }
    }
}
