using System.Xml.Linq;
using TezaSoe.SystemAudioRecording.Core.Recovery;
using TezaSoe.SystemAudioRecording.Core.Settings;
using Xunit;

namespace TezaSoe.SystemAudioRecording.Core.Tests;

public class AppIdentityTests
{
    private static string FindRepoRoot()
    {
        DirectoryInfo? dir = new(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "Directory.Build.props")))
            dir = dir.Parent;
        Assert.NotNull(dir);
        return dir!.FullName;
    }

    private static Dictionary<string, string> ReadPlist(string relativePath)
    {
        XDocument doc = XDocument.Load(Path.Combine(FindRepoRoot(), relativePath));
        XNamespace ns = doc.Root!.Name.Namespace;
        var result = new Dictionary<string, string>();
        foreach (XElement dict in doc.Descendants(ns + "dict"))
        {
            var children = dict.Elements().ToList();
            for (int i = 0; i + 1 < children.Count; i += 2)
            {
                if (children[i].Name == ns + "key")
                    result[children[i].Value] = children[i + 1].Value;
            }
        }
        return result;
    }

    [Fact]
    public void AppName_IsSystemAudioRecorder()
    {
        Assert.Equal("System Audio Recorder", AppConstants.Name);
        XDocument props = XDocument.Load(Path.Combine(FindRepoRoot(), "Directory.Build.props"));
        Assert.Equal("System Audio Recorder", props.Descendants("Product").Single().Value);
    }

    [Fact]
    public void AppVersion_MatchesDirectoryBuildProps()
    {
        XDocument props = XDocument.Load(Path.Combine(FindRepoRoot(), "Directory.Build.props"));
        Assert.Equal(props.Descendants("Version").Single().Value, AppConstants.Version);
    }

    [Fact]
    public void BundleIdentifiers_AreUnchanged()
    {
        Dictionary<string, string> app = ReadPlist("build/macos/Info.plist");
        Dictionary<string, string> diagnostic = ReadPlist("build/macos/Diagnostic-Info.plist");
        Assert.Equal("com.tezasoe.systemaudiorecording", app["CFBundleIdentifier"]);
        Assert.Equal("com.tezasoe.systemaudiorecording.diagnostic", diagnostic["CFBundleIdentifier"]);
    }

    [Fact]
    public void BundleNamesAndUsageDescriptions_UseNewName()
    {
        Dictionary<string, string> app = ReadPlist("build/macos/Info.plist");
        Assert.Equal("System Audio Recorder", app["CFBundleName"]);
        Assert.Equal("System Audio Recorder", app["CFBundleDisplayName"]);
        Assert.Equal("SystemAudioRecorder", app["CFBundleExecutable"]);
        Assert.StartsWith("System Audio Recorder ", app["NSAudioCaptureUsageDescription"]);
        Assert.StartsWith("System Audio Recorder ", app["NSMicrophoneUsageDescription"]);

        Dictionary<string, string> diagnostic = ReadPlist("build/macos/Diagnostic-Info.plist");
        Assert.Equal("System Audio Recorder Diagnostic", diagnostic["CFBundleName"]);
        Assert.Equal("System Audio Recorder Diagnostic", diagnostic["CFBundleDisplayName"]);
        Assert.Equal("SystemAudioRecording.MacOS.Diagnostic", diagnostic["CFBundleExecutable"]);
        Assert.StartsWith("System Audio Recorder Diagnostic ", diagnostic["NSAudioCaptureUsageDescription"]);
        Assert.StartsWith("System Audio Recorder Diagnostic ", diagnostic["NSMicrophoneUsageDescription"]);
    }

    [Fact]
    public void DefaultSettingsPath_IsUnchangedOnCurrentOs()
    {
        string path = SettingsStore.GetDefaultSettingsPath();
        string fileName = Path.GetFileName(path);
        Assert.Equal("settings.json", fileName);
        if (OperatingSystem.IsWindows())
        {
            string root = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            Assert.Equal(Path.Combine(root, "SystemAudioRecording", "settings.json"), path);
        }
        else if (OperatingSystem.IsMacOS())
        {
            string root = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Library", "Application Support");
            Assert.Equal(Path.Combine(root, "SystemAudioRecording", "settings.json"), path);
        }
        else
        {
            string? xdg = Environment.GetEnvironmentVariable("XDG_CONFIG_HOME");
            string root = string.IsNullOrWhiteSpace(xdg)
                ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".config")
                : xdg;
            Assert.Equal(Path.Combine(root, "system-audio-recording", "settings.json"), path);
        }
    }

    [Fact]
    public void PendingRecordingsFolder_IsUnchanged()
    {
        string saveFolder = Path.Combine(Path.GetTempPath(), "sar-save");
        var store = new PendingRecordingStore(saveFolder);
        Assert.Equal(Path.Combine(saveFolder, ".system-audio-recording", "pending"), store.Folder);
    }

    [Fact]
    public void LinuxCaptureModuleStateFolder_IsUnchanged()
    {
        string expected = Path.Combine(
            string.IsNullOrWhiteSpace(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData))
                ? Path.GetTempPath()
                : Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "SystemAudioRecording");
        Assert.Equal(Path.Combine(expected, "linux-capture-modules.txt"), TezaSoe.SystemAudioRecording.Audio.Linux.CaptureModuleState.DefaultPath());
    }

    [Fact]
    public void LibraryAssemblies_HaveRenamedAssemblyNames()
    {
        string[] expected =
        [
            "TezaSoe.SystemAudioRecording.Core",
            "TezaSoe.SystemAudioRecording.Audio.Linux",
            "TezaSoe.SystemAudioRecording.Audio.MacOS",
            "TezaSoe.SystemAudioRecording.Audio.Windows",
        ];
        foreach (string name in expected)
        {
            System.Reflection.Assembly assembly = System.Reflection.Assembly.Load(name);
            Assert.Equal(name, assembly.GetName().Name);
        }
    }

    [Fact]
    public void LibraryPublicTypes_UseRenamedNamespace()
    {
        string[] assemblies =
        [
            "TezaSoe.SystemAudioRecording.Core",
            "TezaSoe.SystemAudioRecording.Audio.Linux",
            "TezaSoe.SystemAudioRecording.Audio.MacOS",
            "TezaSoe.SystemAudioRecording.Audio.Windows",
        ];
        foreach (string name in assemblies)
        {
            System.Reflection.Assembly assembly = System.Reflection.Assembly.Load(name);
            foreach (Type type in assembly.GetExportedTypes())
                Assert.StartsWith("TezaSoe.SystemAudioRecording.", type.Namespace);
        }
    }
}
