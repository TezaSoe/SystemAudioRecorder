using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Avalonia.VisualTree;
using SystemAudioRecorder.App.Services;
using SystemAudioRecorder.App.ViewModels;
using TezaSoe.SystemAudioRecording.Core.Models;
using TezaSoe.SystemAudioRecording.Core.Settings;
using Xunit;

namespace SystemAudioRecorder.App.Tests;

public class RecordPageBannerTests
{
    private static AppSettings Settings(bool microphone = false) => new()
    {
        ConsentAcknowledged = true,
        Format = RecordingFormat.Wav,
        OutputMode = OutputMode.Separate,
        MicrophoneEnabled = microphone,
        SpeakerCaptureMode = SpeakerCaptureMode.SystemAudio,
        DefaultMicrophoneId = "fake-mic",
    };

    private static async Task WaitUntilAsync(Func<bool> condition, int timeoutMilliseconds = 5_000)
    {
        long deadline = Environment.TickCount64 + timeoutMilliseconds;
        while (!condition())
        {
            if (Environment.TickCount64 > deadline)
                throw new TimeoutException("Condition was not met in time.");
            await Task.Delay(10);
        }
    }

    [AvaloniaFact]
    public async Task MissingFolderNotice_IsVisibleAtTopWhileIdle_StateTextStaysVisibleWhenScrolled_AndBothDisappearWhenFolderReturns()
    {
        var harness = new VmHarness(settings: new InMemorySettingsService(Settings()));
        var disk = new FakeDiskSpaceProvider { AvailableBytes = 50L * 1024 * 1024 * 1024 };
        var time = new FakeTimeProvider();
        var vm = new MainWindowViewModel(harness.Backend, harness.Settings, harness.Shell, harness.Probe,
            new AvaloniaUiDispatcher(), engine: harness.Engine, diskSpace: disk, timeProvider: time);
        var window = new MainWindow(vm);
        window.Show();
        try
        {
            window.Width = 680;
            window.Height = 700;
            vm.SetWindowVisible(true);
            await vm.DiskSpaceRefreshTask;
            Dispatcher.UIThread.RunJobs();
            string folder = harness.Settings.Load().SaveFolder!;

            Directory.Delete(folder, recursive: true);
            time.Advance(TimeSpan.FromSeconds(5));
            await vm.DiskSpaceRefreshTask;
            Dispatcher.UIThread.RunJobs();

            Assert.True(vm.ShowSaveFolderMissingNotice);
            Assert.Equal("Save folder not available", vm.StateText);
            Assert.False(vm.ShowDiskSpaceLine);
            ScrollViewer scroll = window.FindControl<ScrollViewer>("PageScrollViewer")!;
            Assert.Equal(0, scroll.Offset.Y);

            TextBlock noticeText = window.GetVisualDescendants().OfType<TextBlock>()
                .First(t => t.IsEffectivelyVisible && t.Text?.StartsWith("The save folder is not available:", StringComparison.Ordinal) == true);
            Border notice = window.GetVisualDescendants().OfType<Border>()
                .First(b => b.IsEffectivelyVisible && b.Classes.Contains("banner") && b.Classes.Contains("warning")
                    && b.GetVisualDescendants().Contains(noticeText));
            Rect noticeBounds = notice.TranslatePoint(new Point(0, 0), window)!.Value is { } origin
                ? new Rect(origin, notice.Bounds.Size)
                : default;
            Assert.True(noticeBounds.Top >= 0 && noticeBounds.Bottom <= window.ClientSize.Height,
                $"notice bounds {noticeBounds} are outside the window");
            Assert.True(noticeBounds.Top < 300, $"notice is not at the top: {noticeBounds.Top}");
            Assert.Contains(window.GetVisualDescendants().OfType<Button>(),
                b => b.IsEffectivelyVisible && b.Content as string == "Change folder…");

            scroll.Offset = new Vector(0, Math.Max(0, scroll.ScrollBarMaximum.Y));
            Dispatcher.UIThread.RunJobs();
            TextBlock state = window.GetVisualDescendants().OfType<TextBlock>()
                .First(t => Grid.GetRow(t.Parent as Control ?? t) == 2 || t.Text == "Save folder not available");
            Assert.Contains(window.GetVisualDescendants().OfType<TextBlock>(),
                t => t.Text == "Save folder not available" && t.IsEffectivelyVisible
                    && t.TranslatePoint(new Point(0, 0), window) is { } p && p.Y >= 0 && p.Y < window.ClientSize.Height);

            Directory.CreateDirectory(folder);
            time.Advance(TimeSpan.FromSeconds(5));
            await vm.DiskSpaceRefreshTask;
            Dispatcher.UIThread.RunJobs();
            Assert.False(vm.ShowSaveFolderMissingNotice);
            Assert.False(vm.ShowLowDiskSpaceWarning);
            Assert.Equal("Ready", vm.StateText);
            Assert.DoesNotContain(window.GetVisualDescendants().OfType<TextBlock>(),
                t => t.IsEffectivelyVisible && t.Text?.StartsWith("The save folder is not available:", StringComparison.Ordinal) == true);
        }
        finally
        {
            window.Close();
            await harness.DisposeAsync();
        }
    }

    [AvaloniaFact]
    public async Task LowDiskWarning_AndBothMeters_AreVisibleWithoutScrollingDuringRecording()
    {
        var harness = new VmHarness(settings: new InMemorySettingsService(Settings(microphone: true)));
        harness.Backend.MicrophonesOverride = [new AudioDeviceInfo("fake-mic", "Built-in Microphone", true, true)];
        var disk = new FakeDiskSpaceProvider { AvailableBytes = 50L * 1024 * 1024 * 1024 };
        var time = new FakeTimeProvider();
        var vm = new MainWindowViewModel(harness.Backend, harness.Settings, harness.Shell, harness.Probe,
            new AvaloniaUiDispatcher(), engine: harness.Engine, diskSpace: disk, timeProvider: time);
        var window = new MainWindow(vm);
        window.Show();
        try
        {
            window.Width = 680;
            window.Height = 700;
            vm.SetWindowVisible(true);
            await vm.DiskSpaceRefreshTask;
            Dispatcher.UIThread.RunJobs();
            await vm.StartCommand.ExecuteAsync(null);
            await WaitUntilAsync(() => vm.State == RecordingState.Recording, 5_000);
            Dispatcher.UIThread.RunJobs();
            ScrollViewer scroll = window.FindControl<ScrollViewer>("PageScrollViewer")!;
            scroll.Offset = new Vector(0, 0);
            Dispatcher.UIThread.RunJobs();

            disk.AvailableBytes = 180L * 1024 * 1024;
            time.Advance(TimeSpan.FromSeconds(5));
            await vm.DiskSpaceRefreshTask;
            Dispatcher.UIThread.RunJobs();

            Assert.True(vm.ShowLowDiskSpaceWarning, "low-disk warning did not appear");
            Assert.False(vm.ShowDiskSpaceLine);
            Assert.Equal(0, scroll.Offset.Y);
            Border bar = window.GetVisualDescendants().OfType<Border>()
                .First(b => Grid.GetRow(b) == 2 && b.ZIndex == 5);
            double barTop = bar.TranslatePoint(new Point(0, 0), window)!.Value.Y;
            Border warning = window.GetVisualDescendants().OfType<Border>()
                .First(b => b.Classes.Contains("disk-warning") && b.IsEffectivelyVisible);
            Point warningTop = warning.TranslatePoint(new Point(0, 0), window)!.Value;
            Assert.True(warningTop.Y >= 0 && warningTop.Y < barTop);
            List<ProgressBar> meters = window.GetVisualDescendants().OfType<ProgressBar>()
                .Where(p => p.IsEffectivelyVisible).ToList();
            Assert.Equal(2, meters.Count);
            foreach (ProgressBar meter in meters)
            {
                Point top = meter.TranslatePoint(new Point(0, 0), window)!.Value;
                Point bottom = meter.TranslatePoint(new Point(meter.Bounds.Width, meter.Bounds.Height), window)!.Value;
                Assert.True(top.Y >= 0 && bottom.Y > top.Y && bottom.Y <= barTop + 0.5,
                    $"meter bounds {top.Y}..{bottom.Y} are outside the visible page above {barTop}");
            }

            await vm.StopCommand.ExecuteAsync(null);
            await WaitUntilAsync(() => !vm.IsActive, 5_000);
        }
        finally
        {
            window.Close();
            await harness.DisposeAsync();
        }
    }

    [AvaloniaFact]
    public async Task MissingFolderError_ReplacesNotice_OffersChangeFolder_AndDismissShowsNotice()
    {
        if (OperatingSystem.IsWindows())
            return;

        var harness = new VmHarness(settings: new InMemorySettingsService(Settings()));
        var time = new FakeTimeProvider();
        var vm = new MainWindowViewModel(harness.Backend, harness.Settings, harness.Shell, harness.Probe,
            new AvaloniaUiDispatcher(), engine: harness.Engine, timeProvider: time);
        var window = new MainWindow(vm);
        window.Show();
        string folder = harness.Settings.Load().SaveFolder!;
        string moved = folder + "-moved";
        try
        {
            window.Width = 680;
            window.Height = 700;
            vm.SetWindowVisible(true);
            await vm.DiskSpaceRefreshTask;
            Dispatcher.UIThread.RunJobs();
            await vm.StartCommand.ExecuteAsync(null);
            await WaitUntilAsync(() => vm.State == RecordingState.Recording, 5_000);
            await WaitUntilAsync(
                () => Directory.EnumerateFiles(folder).Any(f => new FileInfo(f).Length > 0), 5_000);
            Directory.Move(folder, moved);
            File.WriteAllText(folder, "drive removed");
            await vm.StopCommand.ExecuteAsync(null);
            await WaitUntilAsync(() => !vm.IsActive, 5_000);
            Dispatcher.UIThread.RunJobs();

            Assert.True(vm.HasError);
            Assert.StartsWith("The recording stopped because the save folder is no longer available:", vm.ErrorMessage);
            Assert.False(vm.ShowSaveFolderMissingNotice);
            Assert.True(vm.ShowChangeSaveFolderAction);
            Assert.Contains(window.GetVisualDescendants().OfType<TextBlock>(),
                t => t.IsEffectivelyVisible && t.Text == vm.ErrorMessage);
            Assert.Contains(window.GetVisualDescendants().OfType<Button>(),
                b => b.IsEffectivelyVisible && b.Content as string == "Change folder…");
            Assert.DoesNotContain(window.GetVisualDescendants().OfType<TextBlock>(),
                t => t.IsEffectivelyVisible && t.Text?.StartsWith("The save folder is not available:", StringComparison.Ordinal) == true);

            vm.DismissErrorCommand.Execute(null);
            Dispatcher.UIThread.RunJobs();
            Assert.Null(vm.ErrorMessage);
            Assert.True(vm.ShowSaveFolderMissingNotice);
            Assert.Contains(window.GetVisualDescendants().OfType<TextBlock>(),
                t => t.IsEffectivelyVisible && t.Text?.StartsWith("The save folder is not available:", StringComparison.Ordinal) == true);
        }
        finally
        {
            window.Close();
            File.Delete(folder);
            if (Directory.Exists(moved))
                Directory.Move(moved, folder);
            await harness.DisposeAsync();
        }
    }
}
