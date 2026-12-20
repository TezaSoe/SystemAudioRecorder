using System.Diagnostics;

namespace SystemAudioRecording.App.Services;

public interface IAppShell
{
    bool SupportsSystemSettings { get; }
    void OpenFolder(string path);
    void OpenSystemSettings(bool microphone);
}

public sealed class DesktopAppShell : IAppShell
{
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

    public void OpenSystemSettings(bool microphone)
    {
        if (!OperatingSystem.IsMacOS())
            return;

        string uri;
        if (OperatingSystem.IsMacOSVersionAtLeast(13))
            uri = microphone
                ? SystemAudioRecording.Audio.MacOS.MacPermissionLinks.MicrophoneVenturaAndLaterUri
                : SystemAudioRecording.Audio.MacOS.MacPermissionLinks.AudioCaptureVenturaAndLaterUri;
        else
            uri = microphone
                ? SystemAudioRecording.Audio.MacOS.MacPermissionLinks.MicrophoneLegacyUri
                : SystemAudioRecording.Audio.MacOS.MacPermissionLinks.AudioCaptureLegacyUri;

        try
        {
            Process.Start(new ProcessStartInfo("open", $"\"{uri}\"") { UseShellExecute = false });
        }
        catch
        {
        }
    }
}
