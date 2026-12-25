namespace TezaSoe.SystemAudioRecording.Audio.MacOS;

/// <summary>
/// Chooses which input device a recording should use. The initially chosen microphone (the one
/// the user picked, or the default at start) is sticky: while it is connected it is never left,
/// and when it comes back the recording returns to it. When it is missing, the current default
/// input device is used; with no input device at all the result is null and the caller fills time
/// with silence.
/// </summary>
public static class MicrophoneDeviceSelector
{
    public static InputDeviceInfo? Select(IReadOnlyList<InputDeviceInfo> devices, string? stickyUid)
    {
        ArgumentNullException.ThrowIfNull(devices);
        if (devices.Count == 0)
            return null;
        if (!string.IsNullOrEmpty(stickyUid))
        {
            foreach (InputDeviceInfo device in devices)
            {
                if (string.Equals(device.Uid, stickyUid, StringComparison.Ordinal))
                    return device;
            }
        }
        foreach (InputDeviceInfo device in devices)
        {
            if (device.IsDefault)
                return device;
        }
        return devices[0];
    }

    public static bool IsSameDevice(InputDeviceInfo device, uint currentDeviceId, string? currentUid)
    {
        if (!string.IsNullOrEmpty(device.Uid) && !string.IsNullOrEmpty(currentUid))
            return string.Equals(device.Uid, currentUid, StringComparison.Ordinal);
        return device.DeviceId == currentDeviceId;
    }
}
