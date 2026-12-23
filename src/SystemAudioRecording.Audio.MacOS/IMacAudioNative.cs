namespace SystemAudioRecording.Audio.MacOS;

/// <summary>Native helper calls used by the macOS capture sources, behind an interface so tests can fake them.</summary>
internal interface IMacAudioNative
{
    MacCapturePermission AudioCapturePreflight();
    MacCapturePermission MicrophoneAuthorization();
    (uint Numer, uint Denom) GetMachTimebase();
    IReadOnlyList<InputDeviceInfo> ListInputDevices();

    bool? IsBuiltInDevice(uint deviceId) => null;
    string? DefaultOutputUid();

    IntPtr TapCreate(int mode, IReadOnlyList<uint> objectIds, out string error);
    bool TapStart(IntPtr session, out string error);
    void TapStop(IntPtr session);
    void TapDestroy(IntPtr session);
    (int SampleRate, int Channels) TapFormat(IntPtr session);
    int TapRead(IntPtr session, Span<float> destination, int maxFrames, out ulong firstHostTime, out uint flags);
    ulong TapDroppedFrames(IntPtr session);

    IntPtr MicCreate(uint deviceId, out string error);
    bool MicStart(IntPtr session, out string error);
    void MicStop(IntPtr session);
    void MicDestroy(IntPtr session);
    (int SampleRate, int Channels) MicFormat(IntPtr session);
    int MicRead(IntPtr session, Span<float> destination, int maxFrames, out ulong firstHostTime, out uint flags);
    ulong MicDroppedFrames(IntPtr session);
}

internal sealed class DefaultMacAudioNative : IMacAudioNative
{
    public static DefaultMacAudioNative Instance { get; } = new();

    public MacCapturePermission AudioCapturePreflight() => MacAudioNative.AudioCapturePreflight();

    public MacCapturePermission MicrophoneAuthorization() => MacAudioNative.MicrophoneAuthorization();

    public (uint Numer, uint Denom) GetMachTimebase() => MacAudioNative.GetMachTimebase();

    public IReadOnlyList<InputDeviceInfo> ListInputDevices() => MacAudioNative.ListInputDevices();

    public bool? IsBuiltInDevice(uint deviceId) => MacAudioNative.DeviceTransportType(deviceId);

    public string? DefaultOutputUid() => MacAudioNative.DefaultOutputUid();

    public IntPtr TapCreate(int mode, IReadOnlyList<uint> objectIds, out string error)
    {
        uint[] ids = objectIds as uint[] ?? objectIds.ToArray();
        return MacAudioNative.TapCreate(mode, ids, out error);
    }

    public bool TapStart(IntPtr session, out string error) => MacAudioNative.TapStart(session, out error);

    public void TapStop(IntPtr session) => MacAudioNative.TapStop(session);

    public void TapDestroy(IntPtr session) => MacAudioNative.TapDestroy(session);

    public (int SampleRate, int Channels) TapFormat(IntPtr session) => MacAudioNative.TapFormat(session);

    public int TapRead(IntPtr session, Span<float> destination, int maxFrames, out ulong firstHostTime, out uint flags) =>
        MacAudioNative.TapRead(session, destination, maxFrames, out firstHostTime, out flags);

    public ulong TapDroppedFrames(IntPtr session) => MacAudioNative.TapDroppedFrames(session);

    public IntPtr MicCreate(uint deviceId, out string error) => MacAudioNative.MicCreate(deviceId, out error);

    public bool MicStart(IntPtr session, out string error) => MacAudioNative.MicStart(session, out error);

    public void MicStop(IntPtr session) => MacAudioNative.MicStop(session);

    public void MicDestroy(IntPtr session) => MacAudioNative.MicDestroy(session);

    public (int SampleRate, int Channels) MicFormat(IntPtr session) => MacAudioNative.MicFormat(session);

    public int MicRead(IntPtr session, Span<float> destination, int maxFrames, out ulong firstHostTime, out uint flags) =>
        MacAudioNative.MicRead(session, destination, maxFrames, out firstHostTime, out flags);

    public ulong MicDroppedFrames(IntPtr session) => MacAudioNative.MicDroppedFrames(session);
}
