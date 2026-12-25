using TezaSoe.SystemAudioRecording.Audio.MacOS;
using Xunit;

namespace TezaSoe.SystemAudioRecording.Audio.MacOS.Tests;

public class MicrophoneDeviceSelectorTests
{
    private static InputDeviceInfo Device(uint id, string uid, bool isDefault) =>
        new(id, uid, $"Mic {uid}", isDefault, 1, 48000);

    [Fact]
    public void Returns_the_sticky_microphone_while_it_is_connected()
    {
        InputDeviceInfo[] devices = [Device(1, "airpods", false), Device(2, "builtin", true)];
        InputDeviceInfo? selected = MicrophoneDeviceSelector.Select(devices, "airpods");
        Assert.NotNull(selected);
        Assert.Equal("airpods", selected!.Value.Uid);
    }

    [Fact]
    public void Falls_back_to_the_default_microphone_when_the_sticky_one_is_missing()
    {
        InputDeviceInfo[] devices = [Device(2, "builtin", true), Device(3, "usb", false)];
        InputDeviceInfo? selected = MicrophoneDeviceSelector.Select(devices, "airpods");
        Assert.NotNull(selected);
        Assert.Equal("builtin", selected!.Value.Uid);
    }

    [Fact]
    public void Returns_to_the_sticky_microphone_when_it_comes_back()
    {
        InputDeviceInfo[] devices = [Device(1, "airpods", false), Device(2, "builtin", true)];
        InputDeviceInfo? selected = MicrophoneDeviceSelector.Select(devices, "airpods");
        Assert.Equal("airpods", selected!.Value.Uid);
    }

    [Fact]
    public void With_no_sticky_device_uses_the_default_and_keeps_it_while_connected()
    {
        InputDeviceInfo[] devices = [Device(1, "usb", false), Device(2, "builtin", true)];
        InputDeviceInfo? selected = MicrophoneDeviceSelector.Select(devices, null);
        Assert.Equal("builtin", selected!.Value.Uid);
    }

    [Fact]
    public void Returns_null_when_no_input_device_exists()
    {
        Assert.Null(MicrophoneDeviceSelector.Select(Array.Empty<InputDeviceInfo>(), "airpods"));
    }

    [Fact]
    public void With_no_default_flag_uses_the_first_input_device()
    {
        InputDeviceInfo[] devices = [Device(4, "usb", false), Device(5, "builtin", false)];
        InputDeviceInfo? selected = MicrophoneDeviceSelector.Select(devices, null);
        Assert.Equal("usb", selected!.Value.Uid);
    }

    [Fact]
    public void IsSameDevice_compares_by_uid_when_both_have_one_and_by_id_otherwise()
    {
        InputDeviceInfo device = Device(7, "airpods", false);
        Assert.True(MicrophoneDeviceSelector.IsSameDevice(device, 99, "airpods"));
        Assert.False(MicrophoneDeviceSelector.IsSameDevice(device, 7, "builtin"));
        Assert.True(MicrophoneDeviceSelector.IsSameDevice(device, 7, null));
        Assert.False(MicrophoneDeviceSelector.IsSameDevice(device, 8, null));
    }
}
