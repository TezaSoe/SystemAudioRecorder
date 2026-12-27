using System.IO;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Avalonia.VisualTree;
using SystemAudioRecorder.App.Services;
using SystemAudioRecorder.App.ViewModels;
using TezaSoe.SystemAudioRecording.Core.Audio;
using TezaSoe.SystemAudioRecording.Core.Models;
using TezaSoe.SystemAudioRecording.Core.Settings;
using Xunit;

namespace SystemAudioRecorder.App.Tests;

public class SettingsPersistenceTests
{
    private static JsonSettingsService ServiceAt(string path) => new(new SettingsStore(path));

    private static string TempSettingsPath()
    {
        string dir = Path.Combine(Path.GetTempPath(), "sar-settings-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        return Path.Combine(dir, "settings.json");
    }

    private static async Task<MainWindowViewModel> CreateVmAsync(JsonSettingsService service, TestFolder folder, FakeAudioCaptureBackend? backend = null)
    {
        backend ??= new FakeAudioCaptureBackend
        {
            MicrophonesOverride =
            [
                new AudioDeviceInfo("fake-mic", "Fake Microphone", true, null),
                new AudioDeviceInfo("fake-mic-2", "USB Microphone", false, null),
            ],
        };
        var vm = new MainWindowViewModel(
            backend,
            service,
            new RecordingShell(),
            new FakeOutputDeviceProbe(),
            new AvaloniaUiDispatcher(),
            recordingLibrary: new RecordingLibrary(Path.Combine(folder.Path, ".index.json")));
        await vm.InitializeAsync();
        await Wait.UntilAsync(() => vm.Microphones.Count >= 1, what: "microphones to load");
        if (vm.IsScopeApplicationSelected)
            await Wait.UntilAsync(() => !vm.IsLoadingApps && vm.Apps.Count >= 1, what: "apps to load");
        return vm;
    }

    [Fact]
    public async Task RecordPageChoices_RoundTrip_ThroughSettingsFile()
    {
        string path = TempSettingsPath();
        using var folder = new TestFolder();
        JsonSettingsService service = ServiceAt(path);
        using var cleanup = new DirectoryCleanup(Path.GetDirectoryName(path)!);
        AppSettings initial = new()
        {
            SaveFolder = folder.Path,
            ConsentAcknowledged = true,
            SpeakerCaptureMode = SpeakerCaptureMode.SystemAudio,
            OutputMode = OutputMode.Separate,
            MicrophoneEnabled = true,
        };
        service.Save(initial);

        MainWindowViewModel first = await CreateVmAsync(service, folder);
        try
        {
            first.IsScopeApplicationSelected = true;
            first.SelectedApp = first.Apps.Single(a => a.Id == "fake-b");
            first.MicrophoneEnabled = true;
            first.SelectedMicrophone = first.Microphones.Single(m => m.Id == "fake-mic-2");
            first.SelectedFormatChoice = first.FormatOptions.Single(f => f.Value == RecordingFormat.Mp3);
            first.SelectedBitrateChoice = first.BitrateChoices.Single(c => c.Value == 256);
            first.SelectedOutputModeChoice = first.OutputModes.Single(c => c.Value == OutputMode.Both);

            AppSettings stored = service.Load();
            Assert.Equal(CaptureScope.Application, stored.DefaultScope);
            Assert.Equal("fake-b", stored.DefaultApplicationId);
            Assert.Equal("Fake Player B", stored.DefaultApplicationName);
            Assert.True(stored.MicrophoneEnabled);
            Assert.Equal("fake-mic-2", stored.DefaultMicrophoneId);
            Assert.Equal(RecordingFormat.Mp3, stored.Format);
            Assert.Equal(256, stored.Mp3BitrateKbps);
            Assert.Equal(OutputMode.Both, stored.OutputMode);
        }
        finally
        {
            await first.DisposeAsync();
        }

        MainWindowViewModel second = await CreateVmAsync(service, folder);
        try
        {
            Assert.True(second.IsSystemAudioMode);
            Assert.True(second.IsScopeApplicationSelected);
            Assert.Equal("fake-b", second.SelectedApp?.Id);
            Assert.Equal("Fake Player B", second.SelectedApp?.Name);
            Assert.True(second.MicrophoneEnabled);
            Assert.Equal("fake-mic-2", second.SelectedMicrophone?.Id);
            Assert.Equal(RecordingFormat.Mp3, second.SelectedFormatChoice?.Value);
            Assert.Equal(256, second.SelectedBitrateChoice?.Value);
            Assert.Equal(OutputMode.Both, second.SelectedOutputModeChoice?.Value);
            Assert.Equal(OutputMode.Both, second.EffectiveOutputMode);

            second.IsMicrophoneModeSelected = true;
            second.SelectedFormatChoice = second.FormatOptions.Single(f => f.Value == RecordingFormat.Opus);
            second.SelectedBitrateChoice = second.BitrateChoices.Single(c => c.Value == 192);
        }
        finally
        {
            await second.DisposeAsync();
        }

        MainWindowViewModel third = await CreateVmAsync(service, folder);
        try
        {
            Assert.True(third.IsMicrophoneMode);
            Assert.Equal(SpeakerCaptureMode.Microphone, service.Load().SpeakerCaptureMode);
            Assert.Equal(RecordingFormat.Opus, third.SelectedFormatChoice?.Value);
            Assert.Equal(192, third.SelectedBitrateChoice?.Value);
            Assert.Equal(192, service.Load().OpusBitrateKbps);
            Assert.Equal(256, service.Load().Mp3BitrateKbps);
            Assert.Equal(OutputMode.Both, service.Load().OutputMode);

            third.IsSystemAudioModeSelected = true;
            await Wait.UntilAsync(() => third.SelectedApp is not null, what: "apps to load after switching back");
            Assert.True(third.IsScopeApplicationSelected);
            Assert.Equal("fake-b", third.SelectedApp?.Id);
        }
        finally
        {
            await third.DisposeAsync();
        }

        MainWindowViewModel fourth = await CreateVmAsync(service, folder);
        try
        {
            Assert.True(fourth.IsSystemAudioMode);
            Assert.True(fourth.IsScopeApplicationSelected);
            Assert.Equal("fake-b", fourth.SelectedApp?.Id);
            Assert.Equal(RecordingFormat.Opus, fourth.SelectedFormatChoice?.Value);
            Assert.Equal(192, fourth.SelectedBitrateChoice?.Value);
            Assert.Equal(OutputMode.Both, fourth.SelectedOutputModeChoice?.Value);
        }
        finally
        {
            await fourth.DisposeAsync();
        }
    }

    [Fact]
    public async Task NoneScope_RoundTrips_AndSwitchingBackRestoresScope()
    {
        string path = TempSettingsPath();
        using var folder = new TestFolder();
        using var cleanup = new DirectoryCleanup(Path.GetDirectoryName(path)!);
        JsonSettingsService service = ServiceAt(path);
        service.Save(new AppSettings { SaveFolder = folder.Path, ConsentAcknowledged = true });

        MainWindowViewModel first = await CreateVmAsync(service, folder);
        try
        {
            first.IsScopeNoneSelected = true;
            Assert.True(service.Load().DefaultScopeNone);
            Assert.Equal(CaptureScope.System, service.Load().DefaultScope);
        }
        finally
        {
            await first.DisposeAsync();
        }

        MainWindowViewModel second = await CreateVmAsync(service, folder);
        try
        {
            Assert.True(second.IsScopeNoneSelected);
            Assert.False(second.IsScopeSystemSelected);
            Assert.False(second.IsScopeApplicationSelected);
            second.IsScopeSystemSelected = true;
            Assert.False(service.Load().DefaultScopeNone);
            Assert.Equal(CaptureScope.System, service.Load().DefaultScope);
        }
        finally
        {
            await second.DisposeAsync();
        }

        MainWindowViewModel third = await CreateVmAsync(service, folder);
        try
        {
            Assert.True(third.IsScopeSystemSelected);
        }
        finally
        {
            await third.DisposeAsync();
        }
    }

    [Fact]
    public async Task SavedApplication_NotPlayingAtStartup_StaysSelectedAsNotPlaying()
    {
        string path = TempSettingsPath();
        using var folder = new TestFolder();
        using var cleanup = new DirectoryCleanup(Path.GetDirectoryName(path)!);
        string json = $$"""
            {
              "SaveFolder": "{{folder.Path.Replace("\\", "\\\\")}}",
              "DefaultScope": "Application",
              "DefaultApplicationId": "fake-b",
              "DefaultApplicationName": "Saved Player",
              "ConsentAcknowledged": true
            }
            """;
        File.WriteAllText(path, json);
        string before = File.ReadAllText(path);
        JsonSettingsService service = ServiceAt(path);
        var backend = new FakeAudioCaptureBackend
        {
            AppsOverride = [new AudioAppInfo("fake-a", "Fake Player A", "fake-player-a", 101, true)],
            MicrophonesOverride = [new AudioDeviceInfo("fake-mic", "Fake Microphone", true, null)],
        };
        MainWindowViewModel vm = await CreateVmAsync(service, folder, backend);
        try
        {
            Assert.True(vm.IsScopeApplicationSelected);
            Assert.Equal("fake-b", vm.SelectedApp?.Id);
            Assert.Equal("Saved Player", vm.SelectedApp?.Name);
            Assert.Equal("Not playing audio right now", vm.SelectedApp?.Detail);
            Assert.False(vm.SelectedApp?.IsPlaying ?? true);
            Assert.Equal(before, File.ReadAllText(path));
        }
        finally
        {
            await vm.DisposeAsync();
        }
    }

    [Theory]
    [InlineData("pulse:VLC%20media%20player", "VLC media player")]
    [InlineData("com.example.player", "com.example.player")]
    public async Task SavedApplication_WithoutSavedName_ShowsReadableNameAtStartup(string id, string expectedName)
    {
        string path = TempSettingsPath();
        using var folder = new TestFolder();
        using var cleanup = new DirectoryCleanup(Path.GetDirectoryName(path)!);
        string json = $$"""
            {
              "SaveFolder": "{{folder.Path.Replace("\\", "\\\\")}}",
              "DefaultScope": "Application",
              "DefaultApplicationId": "{{id}}",
              "ConsentAcknowledged": true
            }
            """;
        File.WriteAllText(path, json);
        string before = File.ReadAllText(path);
        JsonSettingsService service = ServiceAt(path);
        var backend = new FakeAudioCaptureBackend
        {
            AppsOverride = [new AudioAppInfo("fake-a", "Fake Player A", "fake-player-a", 101, true)],
            MicrophonesOverride = [new AudioDeviceInfo("fake-mic", "Fake Microphone", true, null)],
        };
        MainWindowViewModel vm = await CreateVmAsync(service, folder, backend);
        try
        {
            Assert.True(vm.IsScopeApplicationSelected);
            Assert.Equal(id, vm.SelectedApp?.Id);
            Assert.Equal(expectedName, vm.SelectedApp?.Name);
            Assert.Equal("Not playing audio right now", vm.SelectedApp?.Detail);
            Assert.False(vm.SelectedApp?.IsPlaying ?? true);
            Assert.Equal(before, File.ReadAllText(path));
        }
        finally
        {
            await vm.DisposeAsync();
        }
    }

    [Fact]
    public async Task ExistingSettingsFile_LoadsUnchanged()
    {
        string path = TempSettingsPath();
        using var folder = new TestFolder();
        using var cleanup = new DirectoryCleanup(Path.GetDirectoryName(path)!);
        string json = $$"""
            {
              "SaveFolder": "{{folder.Path.Replace("\\", "\\\\")}}",
              "Format": "Opus",
              "Mp3BitrateKbps": 160,
              "OpusBitrateKbps": 192,
              "OutputMode": "Both",
              "DefaultScope": "Application",
              "SpeakerCaptureMode": "SystemAudio",
              "DefaultApplicationId": "fake-b",
              "MicrophoneEnabled": false,
              "DefaultMicrophoneId": "fake-mic",
              "ConsentAcknowledged": true,
              "SelectedTab": 0
            }
            """;
        File.WriteAllText(path, json);
        string before = File.ReadAllText(path);
        JsonSettingsService service = ServiceAt(path);
        AppSettings loaded = service.Load();
        Assert.False(loaded.DefaultScopeNone);
        Assert.Equal(RecordingFormat.Opus, loaded.Format);
        Assert.Equal(160, loaded.Mp3BitrateKbps);
        Assert.Equal(192, loaded.OpusBitrateKbps);
        Assert.Equal(OutputMode.Both, loaded.OutputMode);
        Assert.Equal(CaptureScope.Application, loaded.DefaultScope);
        Assert.Equal(SpeakerCaptureMode.SystemAudio, loaded.SpeakerCaptureMode);
        Assert.Equal("fake-b", loaded.DefaultApplicationId);
        Assert.False(loaded.MicrophoneEnabled);
        Assert.Equal("fake-mic", loaded.DefaultMicrophoneId);

        MainWindowViewModel vm = await CreateVmAsync(service, folder);
        try
        {
            Assert.True(vm.IsSystemAudioMode);
            Assert.True(vm.IsScopeApplicationSelected);
            Assert.Equal("fake-b", vm.SelectedApp?.Id);
            Assert.False(vm.MicrophoneEnabled);
            Assert.Equal("fake-mic", vm.SelectedMicrophone?.Id);
            Assert.Equal(RecordingFormat.Opus, vm.SelectedFormatChoice?.Value);
            Assert.Equal(192, vm.SelectedBitrateChoice?.Value);
            Assert.Equal(OutputMode.Both, vm.SelectedOutputModeChoice?.Value);
            Assert.Equal(before, File.ReadAllText(path));
        }
        finally
        {
            await vm.DisposeAsync();
        }
    }

    [AvaloniaFact]
    public void SettingsPage_HasOnlySaveFolderAndAboutButton()
    {
        var harness = new VmHarness(settings: new InMemorySettingsService(new AppSettings { ConsentAcknowledged = true }));
        MainWindow window = new(harness.ViewModel);
        try
        {
            window.Show();
            harness.ViewModel.SelectedSection = AppSection.Settings;
            Dispatcher.UIThread.RunJobs();
            List<string> texts = window.GetVisualDescendants().OfType<TextBlock>()
                .Where(t => t.IsEffectivelyVisible)
                .Select(t => t.Text ?? string.Empty)
                .ToList();
            Assert.Contains("SAVE FOLDER", texts);
            Assert.DoesNotContain("RECORDING DEFAULTS", texts);
            Assert.DoesNotContain("DEFAULT SOURCES", texts);
            Assert.DoesNotContain(texts, t => t.Contains("Default source", StringComparison.OrdinalIgnoreCase));
            Assert.DoesNotContain(texts, t => t.Contains("Default app", StringComparison.OrdinalIgnoreCase));
            Assert.DoesNotContain(texts, t => t.Contains("Default microphone", StringComparison.OrdinalIgnoreCase));
            Assert.DoesNotContain(texts, t => t.Contains("Record microphone by default", StringComparison.OrdinalIgnoreCase));
            List<string?> buttons = window.GetVisualDescendants().OfType<Button>()
                .Where(b => b.IsEffectivelyVisible)
                .Select(b => b.Content?.ToString())
                .ToList();
            Assert.Contains("About System Audio Recorder", buttons);
        }
        finally
        {
            window.Close();
        }
    }

    private sealed class DirectoryCleanup : IDisposable
    {
        private readonly string _path;
        public DirectoryCleanup(string path) => _path = path;
        public void Dispose()
        {
            try { Directory.Delete(_path, recursive: true); }
            catch { }
        }
    }
}
