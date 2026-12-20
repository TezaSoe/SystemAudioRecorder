using SystemAudioRecording.Audio.Linux;
using SystemAudioRecording.Audio.MacOS;
using SystemAudioRecording.Core.Audio;

namespace SystemAudioRecording.App.Services;

public static class BackendFactory
{
    public static IAudioCaptureBackend Create()
    {
        if (OperatingSystem.IsLinux())
            return new LinuxAudioCaptureBackend();
        if (OperatingSystem.IsMacOS())
            return new MacOsAudioCaptureBackend();
        return new UnsupportedCaptureBackend();
    }
}
