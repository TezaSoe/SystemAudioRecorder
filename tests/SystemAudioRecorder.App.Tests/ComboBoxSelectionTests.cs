using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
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

public class ComboBoxSelectionTests
{
    private static (MainWindow Window, MainWindowViewModel ViewModel, VmHarness Harness) ShowWindow(AppSettings? settings = null)
    {
        var harness = new VmHarness(settings: new InMemorySettingsService(settings ?? new AppSettings { ConsentAcknowledged = true }));
        harness.Backend.MicrophonesOverride = [new AudioDeviceInfo("fake-mic", "Built-in Microphone", true, true)];
        var vm = new MainWindowViewModel(harness.Backend, harness.Settings, harness.Shell, harness.Probe, new AvaloniaUiDispatcher());
        var window = new MainWindow(vm);
        window.Show();
        Dispatcher.UIThread.RunJobs();
        return (window, vm, harness);
    }

    private static void Close(MainWindow window, VmHarness harness)
    {
        window.Close();
        harness.DisposeAsync().AsTask().GetAwaiter().GetResult();
    }

    private static ComboBox FindCombo(MainWindow window, Func<ComboBox, bool> predicate) =>
        window.GetVisualDescendants().OfType<ComboBox>().First(predicate);

    private static string ClosedBoxText(ComboBox combo) =>
        string.Join(" | ", combo.GetVisualDescendants().OfType<TextBlock>()
            .Where(t => t.IsEffectivelyVisible && !string.IsNullOrWhiteSpace(t.Text))
            .Select(t => t.Text));

    private static void ChooseWithMouse(ComboBox combo, string expectedLabel)
    {
        combo.IsDropDownOpen = true;
        Dispatcher.UIThread.RunJobs();
        Popup popup = combo.GetVisualDescendants().OfType<Popup>().First(p => p.IsOpen);
        Visual child = popup.Child!;
        List<ComboBoxItem> items = child.GetVisualDescendants().OfType<ComboBoxItem>().ToList();
        ComboBoxItem? item = items.FirstOrDefault(i => i.GetVisualDescendants().OfType<TextBlock>().Any(t => t.Text == expectedLabel));
        TopLevel root = TopLevel.GetTopLevel(child)!;
        if (item is null)
        {
            string found = string.Join(" ; ", items.Select(i =>
                $"[{string.Join("/", i.GetVisualDescendants().OfType<TextBlock>().Select(t => t.Text))}|content={i.Content}]"));
            Assert.Fail($"Item '{expectedLabel}' not found in {child.GetType().Name} root {root.GetType().Name}, {items.Count} items: {found}");
        }
        Point center = item.TranslatePoint(new Point(item.Bounds.Width / 2, item.Bounds.Height / 2), root)!.Value;
        root.MouseMove(center);
        root.MouseDown(center, MouseButton.Left);
        root.MouseUp(center, MouseButton.Left);
        Dispatcher.UIThread.RunJobs();
        Assert.False(combo.IsDropDownOpen);
    }

    private static void ChooseWithKeyboardUp(Window window, ComboBox combo, int presses)
    {
        combo.Focus();
        Dispatcher.UIThread.RunJobs();
        window.KeyPress(Key.F4, RawInputModifiers.None, PhysicalKey.F4, null);
        Dispatcher.UIThread.RunJobs();
        Assert.True(combo.IsDropDownOpen);
        for (int i = 0; i < presses; i++)
        {
            window.KeyPress(Key.Up, RawInputModifiers.None, PhysicalKey.ArrowUp, null);
            Dispatcher.UIThread.RunJobs();
        }
        window.KeyPress(Key.Enter, RawInputModifiers.None, PhysicalKey.Enter, null);
        Dispatcher.UIThread.RunJobs();
        Assert.False(combo.IsDropDownOpen);
    }

    [AvaloniaTheory]
    [InlineData(SpeakerCaptureMode.SystemAudio, 192, 192)]
    [InlineData(SpeakerCaptureMode.SystemAudio, 128, 256)]
    [InlineData(SpeakerCaptureMode.Microphone, 192, 192)]
    [InlineData(SpeakerCaptureMode.Microphone, 128, 256)]
    public async Task FormatCombo_MouseChangesInAllDirections_ShowChosenFormat_WithSameAndDifferentBitrates(
        SpeakerCaptureMode captureMode, int mp3Bitrate, int opusBitrate)
    {
        var settings = new AppSettings
        {
            ConsentAcknowledged = true,
            Format = RecordingFormat.Wav,
            OutputMode = OutputMode.Separate,
            MicrophoneEnabled = true,
            SpeakerCaptureMode = captureMode,
            OpusBitrateKbps = opusBitrate,
            Mp3BitrateKbps = mp3Bitrate,
        };
        (MainWindow window, MainWindowViewModel vm, VmHarness harness) = ShowWindow(settings);
        try
        {
            window.Width = 1280;
            window.Height = 900;
            Dispatcher.UIThread.RunJobs();
            FormatChoice[] formats = vm.FormatOptions.ToArray();
            ComboBox combo = FindCombo(window, c => ReferenceEquals(c.ItemsSource, vm.FormatOptions));
            RecordingFormat[] sequence =
            [
                RecordingFormat.Mp3, RecordingFormat.Opus, RecordingFormat.Mp3, RecordingFormat.Wav,
                RecordingFormat.Opus, RecordingFormat.Wav, RecordingFormat.Mp3,
            ];

            foreach (RecordingFormat next in sequence)
                ChooseFormat(window, vm, combo, formats, next);

            await vm.StartCommand.ExecuteAsync(null);
            await Wait.UntilAsync(() => vm.State == RecordingState.Recording, what: "recording to start");
            await vm.StopCommand.ExecuteAsync(null);
            await Wait.UntilAsync(
                () => vm.State is not (RecordingState.Recording or RecordingState.Paused or RecordingState.Stopping or RecordingState.Converting),
                what: "recording to stop");
            Dispatcher.UIThread.RunJobs();
            Assert.True(vm.State is RecordingState.Completed or RecordingState.Idle,
                $"unexpected state after stopping: {vm.State} ({vm.ErrorMessage})");

            foreach (RecordingFormat next in sequence)
                ChooseFormat(window, vm, combo, formats, next);
        }
        finally
        {
            Close(window, harness);
        }
    }

    private static void ChooseFormat(
        MainWindow window, MainWindowViewModel vm, ComboBox combo, FormatChoice[] formats, RecordingFormat target)
    {
        string label = formats.Single(c => c.Value == target).Label;
        ChooseWithMouse(combo, label);
        Dispatcher.UIThread.RunJobs();
        Assert.Equal(target, vm.SelectedFormatChoice?.Value);
        Assert.Equal(label, ClosedBoxText(combo));
        Assert.Equal(3, vm.FormatOptions.Count);
        for (int i = 0; i < formats.Length; i++)
            Assert.Same(formats[i], vm.FormatOptions[i]);
    }

    [AvaloniaFact]
    public void ConverterBitrateCombo_ShowsChosenBitrate_AfterMouseChanges_AndTargetFormatChanges()
    {
        (MainWindow window, MainWindowViewModel vm, VmHarness harness) = ShowWindow();
        try
        {
            window.Width = 1280;
            window.Height = 900;
            vm.ShowConverterPageCommand.Execute(null);
            Dispatcher.UIThread.RunJobs();
            ComboBox formatCombo = FindCombo(window, c => ReferenceEquals(c.ItemsSource, vm.Converter.TargetFormatChoices));
            ComboBox bitrateCombo = FindCombo(window, c => ReferenceEquals(c.ItemsSource, vm.Converter.BitrateChoices));
            Assert.Contains("MP3", ClosedBoxText(formatCombo));
            Assert.True(bitrateCombo.IsVisible);
            Assert.Contains("192 kbps", ClosedBoxText(bitrateCombo));

            ChooseWithMouse(bitrateCombo, "256 kbps");
            Assert.Contains("256 kbps", ClosedBoxText(bitrateCombo));
            Assert.Equal(256, vm.Converter.SelectedBitrate?.Value);

            ChooseWithMouse(formatCombo, "Opus");
            Assert.True(bitrateCombo.IsVisible);
            Assert.Contains("128 kbps", ClosedBoxText(bitrateCombo));
            Assert.Equal(128, vm.Converter.SelectedBitrate?.Value);

            ChooseWithMouse(bitrateCombo, "96 kbps");
            Assert.Contains("96 kbps", ClosedBoxText(bitrateCombo));
            Assert.Equal(96, vm.Converter.SelectedBitrate?.Value);

            ChooseWithMouse(formatCombo, "WAV");
            Assert.False(bitrateCombo.IsVisible);
            ChooseWithMouse(formatCombo, "MP3");
            Assert.True(bitrateCombo.IsVisible);
            Assert.Contains("192 kbps", ClosedBoxText(bitrateCombo));
            Assert.Equal(192, vm.Converter.SelectedBitrate?.Value);

            ChooseWithMouse(bitrateCombo, "320 kbps");
            Assert.Contains("320 kbps", ClosedBoxText(bitrateCombo));
            Assert.Equal(320, vm.Converter.SelectedBitrate?.Value);
        }
        finally
        {
            Close(window, harness);
        }
    }

    [AvaloniaFact]
    public void FormatCombo_ShowsChosenFormat_AfterMouseAndKeyboardChanges_InBothModes()
    {
        var settings = new AppSettings
        {
            ConsentAcknowledged = true,
            Format = RecordingFormat.Wav,
            OutputMode = OutputMode.Separate,
            MicrophoneEnabled = true,
            SpeakerCaptureMode = SpeakerCaptureMode.SystemAudio,
            OpusBitrateKbps = 192,
            Mp3BitrateKbps = 192,
        };
        (MainWindow window, MainWindowViewModel vm, VmHarness harness) = ShowWindow(settings);
        try
        {
            window.Width = 1280;
            window.Height = 800;
            Dispatcher.UIThread.RunJobs();
            ComboBox combo = FindCombo(window, c => ReferenceEquals(c.ItemsSource, vm.FormatOptions));
            Assert.Contains("WAV", ClosedBoxText(combo));

            ChooseWithMouse(combo, "MP3 — ~86 MB per hour per file at 192 kbps");
            Assert.Contains("MP3 — ~86 MB per hour per file at 192 kbps", ClosedBoxText(combo));

            ChooseWithMouse(combo, "Opus — ~86 MB per hour per file at 192 kbps");
            Assert.Contains("Opus — ~86 MB per hour per file at 192 kbps", ClosedBoxText(combo));

            ChooseWithKeyboardUp(window, combo, 1);
            Assert.Contains("MP3 — ~86 MB per hour per file at 192 kbps", ClosedBoxText(combo));

            ChooseWithKeyboardUp(window, combo, 1);
            Assert.Contains("WAV", ClosedBoxText(combo));
        }
        finally
        {
            Close(window, harness);
        }
    }
}
