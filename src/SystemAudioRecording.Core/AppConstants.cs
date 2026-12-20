namespace SystemAudioRecording.Core;

public static class AppConstants
{
    public const string Name = "System Audio Recording";
    public const string CopyrightHolder = "Tay Zar (TezaSoe)";
    public const string CopyrightYear = "2026";
    public const string License = "MIT";
    public const string Version = "1.0.0";

    public const int SampleRate = 48_000;
    public const int Channels = 2;
    public const int BitsPerSample = 16;
    public const int BytesPerFrame = Channels * (BitsPerSample / 8);

    public const int DefaultMp3BitrateKbps = 192;
    public const int DefaultOpusBitrateKbps = 96;
    public const int MinimumMp3BitrateKbps = 64;
    public const int MaximumMp3BitrateKbps = 320;
    public const int SilentSourceWarningSeconds = 10;
    public const int ZeroSignalWarningSeconds = 2;
    public const int Rf64ReserveBytes = 36;
}
