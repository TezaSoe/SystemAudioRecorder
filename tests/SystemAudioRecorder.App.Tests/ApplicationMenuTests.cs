using System.Reflection;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using SystemAudioRecorder.App.Services;
using SystemAudioRecorder.App.ViewModels;
using TezaSoe.SystemAudioRecording.Core;
using TezaSoe.SystemAudioRecording.Core.Models;
using TezaSoe.SystemAudioRecording.Core.Recording;
using TezaSoe.SystemAudioRecording.Core.Settings;
using Xunit;

namespace SystemAudioRecorder.App.Tests;

public class ApplicationMenuTests
{
    private static IEnumerable<NativeMenuItem> Flatten(IEnumerable<NativeMenuItemBase> items)
    {
        foreach (NativeMenuItemBase item in items)
        {
            if (item is not NativeMenuItem menuItem)
                continue;
            yield return menuItem;
            if (menuItem.Menu is not null)
            {
                foreach (NativeMenuItem child in Flatten(menuItem.Menu.Items))
                    yield return child;
            }
        }
    }

    private static void Click(NativeMenuItem item)
    {
        FieldInfo? field = typeof(NativeMenuItem).GetField("Click", BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.NotNull(field);
        Delegate? handler = field!.GetValue(item) as Delegate;
        Assert.NotNull(handler);
        handler!.DynamicInvoke(item, EventArgs.Empty);
    }

    [AvaloniaFact]
    public void ApplicationName_IsAppConstantsName()
    {
        Assert.Equal(AppConstants.Name, Application.Current!.Name);
    }

    [AvaloniaFact]
    public void ApplicationMenu_HasAboutItem_AndNoAvaloniaText()
    {
        NativeMenu? menu = NativeMenu.GetMenu(Application.Current!);
        Assert.NotNull(menu);
        Assert.Null(NativeDock.GetMenu(Application.Current!));
        List<string> headers = Flatten(menu!.Items)
            .Select(i => i.Header?.ToString() ?? string.Empty)
            .ToList();
        Assert.Contains($"About {AppConstants.Name}", headers);
        Assert.DoesNotContain(headers, h => h.Contains("Avalonia", StringComparison.OrdinalIgnoreCase));
    }

    [AvaloniaFact]
    public async Task AboutMenuItem_RequestsAboutWindow_WhenIdleAndWhileRecording()
    {
        NativeMenu menu = NativeMenu.GetMenu(Application.Current!)!;
        NativeMenuItem about = Flatten(menu.Items)
            .Single(i => i.Header?.ToString() == $"About {AppConstants.Name}");
        var app = (App)Application.Current!;
        var harness = new VmHarness(
            settings: new InMemorySettingsService(new AppSettings { ConsentAcknowledged = true }),
            tray: new FakeTrayIndicator());
        MainWindowViewModel vm = harness.ViewModel;
        int showRequests = 0;
        int aboutRequests = 0;
        vm.ShowMainWindowRequested += () => showRequests++;
        vm.ShowAboutRequested += () => aboutRequests++;
        app.ViewModel = vm;
        try
        {
            Assert.Equal(AppSection.Record, vm.SelectedSection);
            Click(about);
            Assert.Equal(AppSection.Record, vm.SelectedSection);
            Assert.Equal(1, aboutRequests);
            Assert.Equal(0, showRequests);

            vm.SelectedSection = AppSection.Record;
            await vm.StartCommand.ExecuteAsync(null);
            await Wait.UntilAsync(() => vm.State == RecordingState.Recording, what: "recording to start");
            Click(about);
            Assert.Equal(AppSection.Record, vm.SelectedSection);
            Assert.Equal(2, aboutRequests);
            Assert.Equal(0, showRequests);
            Assert.Equal(RecordingState.Recording, vm.State);

            await vm.StopAsync();
        }
        finally
        {
            app.ViewModel = null;
            await harness.DisposeAsync();
        }
    }
}
