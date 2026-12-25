using TezaSoe.SystemAudioRecording.Core;

namespace TezaSoe.SystemAudioRecording.Audio.MacOS;

/// <summary>System Settings locations and user-facing wording for macOS capture permissions.</summary>
public static class MacPermissionLinks
{
    public const string AudioCaptureLegacyUri = "x-apple.systempreferences:com.apple.preference.security?Privacy_ScreenCapture";
    public const string AudioCaptureVenturaAndLaterUri = "x-apple.systempreferences:com.apple.settings.PrivacySecurity?Privacy_ScreenCapture";
    public const string MicrophoneLegacyUri = "x-apple.systempreferences:com.apple.preference.security?Privacy_Microphone";
    public const string MicrophoneVenturaAndLaterUri = "x-apple.systempreferences:com.apple.settings.PrivacySecurity?Privacy_Microphone";

    public const string AudioCapturePane = "System Settings > Privacy & Security > Screen & System Audio Recording";
    public const string MicrophonePane = "System Settings > Privacy & Security > Microphone";

    /// <summary>Deep link for the System Audio Recording permission (macOS 15 moved it into PrivacySecurity).</summary>
    public static string AudioCaptureUri(int macOSMajorVersion) =>
        macOSMajorVersion >= 15 ? AudioCaptureVenturaAndLaterUri : AudioCaptureLegacyUri;

    public static string MicrophoneUri(int macOSMajorVersion) =>
        macOSMajorVersion >= 15 ? MicrophoneVenturaAndLaterUri : MicrophoneLegacyUri;

    public static string AudioCapturePermissionDeniedMessage(string sourceName) =>
        $"macOS has not given {sourceName} permission to record system audio. Open {AudioCapturePane}, turn on System Audio Recording for \"{AppConstants.Name}\" (or the app hosting it), then start again.";

    public static string MicrophonePermissionDeniedMessage(string sourceName) =>
        $"macOS has not given {sourceName} microphone permission. Open {MicrophonePane}, turn on \"{AppConstants.Name}\", then start again.";

    public static string SilenceHintMessage(string sourceName) =>
        $"No audio samples have arrived from {sourceName}. Nothing may be playing, recording permission may have been denied (open {AudioCapturePane}), or the content may be protected (DRM).";
}
