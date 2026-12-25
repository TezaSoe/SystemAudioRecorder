using SystemAudioRecorder.App.ViewModels;
using TezaSoe.SystemAudioRecording.Core.Audio;
using TezaSoe.SystemAudioRecording.Core.Recording;
using Xunit;

namespace SystemAudioRecorder.App.Tests;

public class TrackLevelViewModelTests
{
    private static TrackStatus Status(string key, string displayName, string? currentDeviceName) =>
        new(key, displayName, new LevelReading(0.1f, 0.1f), false, 0, CurrentDeviceName: currentDeviceName);

    [Fact]
    public void MicrophoneTrack_ShowsCurrentDeviceName_AndFallsBackToDisplayName()
    {
        var track = new TrackLevelViewModel("microphone", "Tay Zar's AirPods Pro");

        track.Update(Status("microphone", "Tay Zar's AirPods Pro", null));
        Assert.Equal("Tay Zar's AirPods Pro", track.DisplayName);

        track.Update(Status("microphone", "Tay Zar's AirPods Pro", "Built-in Microphone"));
        Assert.Equal("Built-in Microphone", track.DisplayName);

        track.Update(Status("microphone", "Tay Zar's AirPods Pro", "Tay Zar's AirPods Pro"));
        Assert.Equal("Tay Zar's AirPods Pro", track.DisplayName);

        track.Update(Status("microphone", "Tay Zar's AirPods Pro", "   "));
        Assert.Equal("Tay Zar's AirPods Pro", track.DisplayName);
    }

    [Fact]
    public void SystemTrack_IgnoresCurrentDeviceName()
    {
        var track = new TrackLevelViewModel("system", "System audio");

        track.Update(Status("system", "MacBook Pro Speakers", "BlackHole 2ch"));

        Assert.Equal("MacBook Pro Speakers", track.DisplayName);
    }
}
