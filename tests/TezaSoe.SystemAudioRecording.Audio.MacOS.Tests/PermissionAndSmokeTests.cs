using TezaSoe.SystemAudioRecording.Audio.MacOS;
using TezaSoe.SystemAudioRecording.Core;
using TezaSoe.SystemAudioRecording.Core.Models;
using Xunit;

namespace TezaSoe.SystemAudioRecording.Audio.MacOS.Tests;

public class PermissionAndSmokeTests
{
    [Fact]
    public void PermissionLinks_PointAtTheRightSystemSettingsPane()
    {
        Assert.Contains("Privacy_ScreenCapture", MacPermissionLinks.AudioCaptureUri(14));
        Assert.Contains("Privacy_ScreenCapture", MacPermissionLinks.AudioCaptureUri(15));
        Assert.NotEqual(MacPermissionLinks.AudioCaptureUri(14), MacPermissionLinks.AudioCaptureUri(15));
        Assert.Contains("com.apple.settings.PrivacySecurity", MacPermissionLinks.AudioCaptureUri(15));
        Assert.Contains("Privacy_Microphone", MacPermissionLinks.MicrophoneUri(14));
        Assert.Contains("Privacy_Microphone", MacPermissionLinks.MicrophoneUri(15));

        string audioMessage = MacPermissionLinks.AudioCapturePermissionDeniedMessage("system audio");
        Assert.Contains(MacPermissionLinks.AudioCapturePane, audioMessage);
        Assert.Contains(AppConstants.Name, audioMessage);

        string microphoneMessage = MacPermissionLinks.MicrophonePermissionDeniedMessage("\"Microphone\"");
        Assert.Contains(MacPermissionLinks.MicrophonePane, microphoneMessage);

        string silence = MacPermissionLinks.SilenceHintMessage("system audio");
        Assert.Contains("Nothing may be playing", silence);
        Assert.Contains(MacPermissionLinks.AudioCapturePane, silence);
        Assert.Contains("DRM", silence);
    }

    [Fact]
    public void NativeHelper_LoadsAndCoreAudioListsDevicesAndProcesses_OnMacOS()
    {
        if (!OperatingSystem.IsMacOS())
            return; // the helper is macOS-only; pure logic tests above run on every OS

        Assert.True(MacAudioNative.TryLoad(out string? error), error ?? "helper failed to load");

        // Listing devices and audio processes must work without any recording permission.
        IReadOnlyList<InputDeviceInfo> devices = MacAudioNative.ListInputDevices();
        Assert.NotNull(devices);
        IReadOnlyList<RawAudioProcess> processes = MacAudioNative.ListAudioProcesses();
        Assert.NotNull(processes);
        IReadOnlyList<RunningAppInfo> apps = MacAudioNative.ListRunningApps();
        Assert.NotEmpty(apps);

        Assert.True(MacAudioNative.TapSupported());
        MacCapturePermission preflight = MacAudioNative.AudioCapturePreflight();
        Assert.True(preflight == MacCapturePermission.Unknown
            || preflight == MacCapturePermission.Authorized
            || preflight == MacCapturePermission.Denied
            || preflight == MacCapturePermission.Undetermined);
        MacCapturePermission microphone = MacAudioNative.MicrophoneAuthorization();
        Assert.True(microphone == MacCapturePermission.Unknown
            || microphone == MacCapturePermission.Authorized
            || microphone == MacCapturePermission.Denied
            || microphone == MacCapturePermission.Undetermined);
    }

    [Fact]
    public void Backend_ReportsSupportedWithReason_OnMacOS()
    {
        if (!OperatingSystem.IsMacOS())
            return;
        var backend = new MacOsAudioCaptureBackend();
        Assert.Equal(MacOsAudioCaptureBackend.BackendName, backend.Name);
        BackendAvailability availability = backend.Availability;
        Assert.True(availability.IsSupported, availability.Reason ?? "backend reported unsupported");
    }
}
