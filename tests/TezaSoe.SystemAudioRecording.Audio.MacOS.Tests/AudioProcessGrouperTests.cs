using TezaSoe.SystemAudioRecording.Audio.MacOS;
using Xunit;

namespace TezaSoe.SystemAudioRecording.Audio.MacOS.Tests;

public class AudioProcessGrouperTests
{
    private static RawAudioProcess Process(
        int pid,
        int parentPid,
        uint objectId,
        string bundleId,
        string name = "",
        string executablePath = "",
        bool output = false,
        bool input = false) =>
        new(pid, parentPid, objectId, bundleId, name, executablePath, output, input, output || input);

    [Fact]
    public void BrowserHelperProcesses_AreGroupedUnderParentApp()
    {
        var processes = new[]
        {
            Process(100, 1, 1001, "com.google.Chrome", "Google Chrome", "/Applications/Google Chrome.app/Contents/MacOS/Google Chrome"),
            Process(110, 100, 1002, "com.google.Chrome.helper", "Google Chrome Helper (Renderer)", "/Applications/Google Chrome.app/Contents/Frameworks/Google Chrome Framework.framework/Helpers/Chrome Helper", output: true),
            Process(120, 100, 1003, "com.google.Chrome.helper", "Google Chrome Helper (Audio)", "/Applications/Google Chrome.app/Contents/Frameworks/Google Chrome Framework.framework/Helpers/Chrome Helper", output: true),
        };
        var apps = new[]
        {
            new RunningAppInfo(100, "com.google.Chrome", "Google Chrome", "/Applications/Google Chrome.app"),
        };

        GroupedAudioApp group = Assert.Single(AudioProcessGrouper.Group(processes, apps, selfPid: 999));
        Assert.Equal("com.google.Chrome", group.Id);
        Assert.Equal("Google Chrome", group.Name);
        Assert.True(group.IsPlaying);
        Assert.Equal([1001u, 1002u, 1003u], group.AudioObjectIds.OrderBy(id => id));
        Assert.Contains("3 audio processes", group.Detail);
    }

    [Fact]
    public void SafariWebKitHelper_ReparentedToLaunchd_IsAttributedByBundlePath()
    {
        var processes = new[]
        {
            Process(300, 1, 3001, "com.apple.WebKit.WebContent", "com.apple.WebKit.WebContent",
                "/Applications/Safari.app/Contents/Frameworks/WebKit.framework/Versions/A/XPCServices/com.apple.WebKit.WebContent.xpc/Contents/MacOS/com.apple.WebKit.WebContent",
                output: true),
        };
        var apps = new[]
        {
            new RunningAppInfo(250, "com.apple.Safari", "Safari", "/Applications/Safari.app"),
            new RunningAppInfo(400, "com.apple.finder", "Finder", "/System/Library/CoreServices/Finder.app"),
        };

        GroupedAudioApp group = Assert.Single(AudioProcessGrouper.Group(processes, apps, selfPid: 999));
        Assert.Equal("com.apple.Safari", group.Id);
        Assert.Equal("Safari", group.Name);
        Assert.True(group.IsPlaying);
    }

    [Fact]
    public void HelperWithUnknownParent_IsAttributedByBundleIdPrefix()
    {
        var processes = new[]
        {
            Process(510, 1, 5101, "com.spotify.client.helper", "Spotify Helper", "/opt/whatever", output: true),
        };
        var apps = new[]
        {
            new RunningAppInfo(500, "com.spotify.client", "Spotify", "/Applications/Spotify.app"),
        };

        GroupedAudioApp group = Assert.Single(AudioProcessGrouper.Group(processes, apps, selfPid: 999));
        Assert.Equal("com.spotify.client", group.Id);
        Assert.Equal("Spotify", group.Name);
    }

    [Fact]
    public void UnmatchedProcess_FallsBackToRootProcessIdentity()
    {
        var processes = new[]
        {
            Process(700, 600, 7001, "", "my-daemon", "/usr/local/bin/my-daemon", output: true),
            Process(600, 1, 6001, "com.example.wrapper", "wrapper", "/usr/local/bin/wrapper", output: true),
        };

        GroupedAudioApp group = Assert.Single(AudioProcessGrouper.Group(processes, [], selfPid: 999));
        Assert.Equal("com.example.wrapper", group.Id);
        Assert.Equal("wrapper", group.Name);
        Assert.Equal(2, group.AudioObjectIds.Count);
    }

    [Fact]
    public void ListeningToSelf_IsExcluded()
    {
        var processes = new[]
        {
            Process(42, 1, 4201, "com.example.recorder", "Recorder", "/Applications/Recorder.app/Contents/MacOS/Recorder", output: true),
            Process(50, 1, 5001, "com.apple.Music", "Music", "/System/Applications/Music.app/Contents/MacOS/Music", output: true),
        };
        var apps = new[]
        {
            new RunningAppInfo(42, "com.example.recorder", "Recorder", "/Applications/Recorder.app"),
            new RunningAppInfo(50, "com.apple.Music", "Music", "/System/Applications/Music.app"),
        };

        GroupedAudioApp group = Assert.Single(AudioProcessGrouper.Group(processes, apps, selfPid: 42));
        Assert.Equal("com.apple.Music", group.Id);
    }

    [Fact]
    public void SilentApps_AreReportedAsNotPlaying_AndPlayingAppsSortFirst()
    {
        var processes = new[]
        {
            Process(10, 1, 101, "com.apple.Music", "Music", "/System/Applications/Music.app/Contents/MacOS/Music", output: false),
            Process(20, 1, 201, "com.spotify.client", "Spotify", "/Applications/Spotify.app/Contents/MacOS/Spotify", output: true),
        };
        var apps = new[]
        {
            new RunningAppInfo(10, "com.apple.Music", "Music", "/System/Applications/Music.app"),
            new RunningAppInfo(20, "com.spotify.client", "Spotify", "/Applications/Spotify.app"),
        };

        IReadOnlyList<GroupedAudioApp> groups = AudioProcessGrouper.Group(processes, apps, selfPid: 999);
        Assert.Equal(2, groups.Count);
        Assert.Equal("com.spotify.client", groups[0].Id);
        Assert.True(groups[0].IsPlaying);
        Assert.Equal("com.apple.Music", groups[1].Id);
        Assert.False(groups[1].IsPlaying);
    }

    [Fact]
    public void BundlePrefixMatching_DoesNotConfuseSiblingBundles()
    {
        Assert.True(AudioProcessGrouper.IsBundleOrHelperOf("com.google.Chrome.helper", "com.google.Chrome"));
        Assert.True(AudioProcessGrouper.IsBundleOrHelperOf("com.google.Chrome", "com.google.Chrome"));
        Assert.False(AudioProcessGrouper.IsBundleOrHelperOf("com.google.ChromeBeta", "com.google.Chrome"));
        Assert.False(AudioProcessGrouper.IsBundleOrHelperOf("com.google.Chrome", "com.google.Chrome.helper"));
    }

    [Fact]
    public void BundlePathMatching_RequiresDirectoryBoundary()
    {
        Assert.True(AudioProcessGrouper.IsInsideBundle("/Applications/Safari.app/Contents/MacOS/Safari", "/Applications/Safari.app"));
        Assert.False(AudioProcessGrouper.IsInsideBundle("/Applications/Safari.app2/Contents/MacOS/Safari", "/Applications/Safari.app"));
        Assert.False(AudioProcessGrouper.IsInsideBundle("/Applications/Safari.app", "/Applications/Safari.app"));
    }
}
