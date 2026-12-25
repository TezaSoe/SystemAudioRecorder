using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Avalonia.VisualTree;
using SystemAudioRecorder.App.Services;
using SystemAudioRecorder.App.ViewModels;
using TezaSoe.SystemAudioRecording.Core.Audio;
using TezaSoe.SystemAudioRecording.Core.Models;
using TezaSoe.SystemAudioRecording.Core.Recording;
using TezaSoe.SystemAudioRecording.Core.Settings;
using Xunit;

namespace SystemAudioRecorder.App.Tests;

public class RecordPageLayoutTests
{
    [AvaloniaFact]
    public async Task RecordingCard_IsHiddenWhileIdle_FirstWhenRecording_MetersVisibleAboveBar_AfterStartFromScrolledPage()
    {
        var settings = new AppSettings
        {
            ConsentAcknowledged = true,
            Format = RecordingFormat.Wav,
            OutputMode = OutputMode.Separate,
            MicrophoneEnabled = true,
            SpeakerCaptureMode = SpeakerCaptureMode.SystemAudio,
            DefaultMicrophoneId = "fake-mic",
        };
        var harness = new VmHarness(settings: new InMemorySettingsService(settings));
        harness.Backend.MicrophonesOverride = [new AudioDeviceInfo("fake-mic", "Built-in Microphone", true, true)];
        var disk = new FakeDiskSpaceProvider { AvailableBytes = 180L * 1024 * 1024 };
        var vm = new MainWindowViewModel(harness.Backend, harness.Settings, harness.Shell, harness.Probe,
            new AvaloniaUiDispatcher(), engine: harness.Engine, diskSpace: disk);
        var window = new MainWindow(vm);
        window.Show();
        try
        {
            window.Width = 680;
            window.Height = 700;
            vm.NotifyTrayUnavailable();
            Dispatcher.UIThread.RunJobs();
            vm.SetWindowVisible(true);
            await vm.DiskSpaceRefreshTask;
            Dispatcher.UIThread.RunJobs();
            Assert.True(vm.ShowLowDiskSpaceWarning, "low-disk warning did not appear");

            TextBlock recordingHeading = window.GetVisualDescendants().OfType<TextBlock>().First(t => t.Text == "RECORDING");
            TextBlock audioHeading = window.GetVisualDescendants().OfType<TextBlock>().First(t => t.Text == "AUDIO SOURCE");
            Assert.False(recordingHeading.IsEffectivelyVisible);
            Assert.True(audioHeading.IsEffectivelyVisible);

            ScrollViewer scroll = window.FindControl<ScrollViewer>("PageScrollViewer")!;
            scroll.Offset = new Vector(0, 500);
            Dispatcher.UIThread.RunJobs();
            Assert.True(scroll.Offset.Y > 0,
                $"page could not be scrolled down before Start: extent {scroll.Extent.Height}, viewport {scroll.Viewport.Height}, max {scroll.ScrollBarMaximum.Y}, client {window.ClientSize.Height}, content {((Control)scroll.Content!).Bounds.Height}, warning visible {window.GetVisualDescendants().OfType<Border>().Any(b => b.Classes.Contains("disk-warning") && b.IsEffectivelyVisible)}");

            await vm.StartCommand.ExecuteAsync(null);
            await Wait.UntilAsync(() => vm.State == RecordingState.Recording, what: "recording to start");
            Dispatcher.UIThread.RunJobs();
            Dispatcher.UIThread.RunJobs();

            Assert.True(vm.IsActive);
            Assert.Equal(0, scroll.Offset.Y);
            Assert.True(recordingHeading.IsEffectivelyVisible);
            Point recTop = recordingHeading.TranslatePoint(new Point(0, 0), window)!.Value;
            Point audioTop = audioHeading.TranslatePoint(new Point(0, 0), window)!.Value;
            Assert.True(recTop.Y < audioTop.Y, "RECORDING card is not above AUDIO SOURCE");

            Assert.Equal(2, vm.Tracks.Count);
            Border bar = window.GetVisualDescendants().OfType<Border>()
                .First(b => Grid.GetRow(b) == 2 && b.ZIndex == 5);
            double barTop = bar.TranslatePoint(new Point(0, 0), window)!.Value.Y;
            List<ProgressBar> meters = window.GetVisualDescendants().OfType<ProgressBar>()
                .Where(p => p.IsEffectivelyVisible).ToList();
            Assert.Equal(2, meters.Count);
            foreach (ProgressBar meter in meters)
            {
                Point top = meter.TranslatePoint(new Point(0, 0), window)!.Value;
                Point bottom = meter.TranslatePoint(new Point(meter.Bounds.Width, meter.Bounds.Height), window)!.Value;
                Assert.True(top.Y >= 0 && bottom.Y > top.Y, "meter lies outside the visible page");
                Assert.True(bottom.Y <= barTop + 0.5,
                    $"meter bottom {bottom.Y} is below the button bar at {barTop}");
            }

            scroll.Offset = new Vector(0, 120);
            Dispatcher.UIThread.RunJobs();
            await vm.PauseCommand.ExecuteAsync(null);
            await Wait.UntilAsync(() => vm.State == RecordingState.Paused, what: "recording to pause");
            Dispatcher.UIThread.RunJobs();
            await vm.ResumeCommand.ExecuteAsync(null);
            await Wait.UntilAsync(() => vm.State == RecordingState.Recording, what: "recording to resume");
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(120, scroll.Offset.Y);

            await vm.StopCommand.ExecuteAsync(null);
            await Wait.UntilAsync(
                () => vm.State is not (RecordingState.Recording or RecordingState.Paused or RecordingState.Stopping or RecordingState.Converting),
                what: "recording to stop");
            Dispatcher.UIThread.RunJobs();
            Assert.False(recordingHeading.IsEffectivelyVisible);
        }
        finally
        {
            window.Close();
            harness.DisposeAsync().AsTask().GetAwaiter().GetResult();
        }
    }
}
