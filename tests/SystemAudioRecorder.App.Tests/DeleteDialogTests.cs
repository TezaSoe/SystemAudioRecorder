using System.IO;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Threading;
using Avalonia.VisualTree;
using SystemAudioRecorder.App.Services;
using SystemAudioRecorder.App.ViewModels;
using TezaSoe.SystemAudioRecording.Core.Models;
using TezaSoe.SystemAudioRecording.Core.Settings;
using Xunit;

namespace SystemAudioRecorder.App.Tests;

public class DeleteDialogTests
{
    private static string WriteWav(string folder, string fileName)
    {
        string path = Path.Combine(folder, fileName);
        int dataBytes = 48_000 * 2;
        using FileStream stream = File.Create(path);
        using var writer = new BinaryWriter(stream);
        writer.Write("RIFF"u8);
        writer.Write(36 + dataBytes);
        writer.Write("WAVE"u8);
        writer.Write("fmt "u8);
        writer.Write(16);
        writer.Write((short)1);
        writer.Write((short)1);
        writer.Write(48_000);
        writer.Write(48_000 * 2);
        writer.Write((short)2);
        writer.Write((short)16);
        writer.Write("data"u8);
        writer.Write(dataBytes);
        writer.Write(new byte[dataBytes]);
        return path;
    }

    private static (MainWindow Window, MainWindowViewModel ViewModel, VmHarness Harness) ShowWindow(AppSettings settings, int recordings = 0)
    {
        var harness = new VmHarness(settings: new InMemorySettingsService(settings));
        string folder = string.IsNullOrWhiteSpace(settings.SaveFolder) ? harness.Folder.Path : settings.SaveFolder;
        for (int i = 0; i < recordings; i++)
            WriteWav(folder, $"2026-12-01_10-00-{i:D2}_system.wav");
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

    private static Button VisibleButton(Window window, string content) =>
        window.GetVisualDescendants().OfType<Button>()
            .First(b => b.IsEffectivelyVisible && b.Content?.ToString() == content);

    private static void Click(Window window, Button button)
    {
        Point center = button.TranslatePoint(new Point(button.Bounds.Width / 2, button.Bounds.Height / 2), window)!.Value;
        window.MouseMove(center);
        window.MouseDown(center, MouseButton.Left);
        window.MouseUp(center, MouseButton.Left);
        Dispatcher.UIThread.RunJobs();
    }

    private static void AssertInsideWindow(Window window, Visual visual, string what)
    {
        Point? topLeft = visual.TranslatePoint(new Point(0, 0), window);
        Point? bottomRight = visual.TranslatePoint(new Point(visual.Bounds.Width, visual.Bounds.Height), window);
        Assert.True(topLeft is not null && bottomRight is not null, $"{what} is not in the window");
        Assert.True(topLeft!.Value.X >= -0.5 && topLeft.Value.Y >= -0.5, $"{what} starts outside the window");
        Assert.True(bottomRight!.Value.X <= window.ClientSize.Width + 0.5, $"{what} is beyond the right edge");
        Assert.True(bottomRight.Value.Y <= window.ClientSize.Height + 0.5,
            $"{what} bottom {bottomRight.Value.Y} is below window height {window.ClientSize.Height}");
        Assert.True(bottomRight.Value.Y > 0 && bottomRight.Value.X > 0, $"{what} lies above the window");
    }

    [AvaloniaFact]
    public void DeleteDialog_IsVisibleInWindow_CancelEscAndEnterDoNotDelete_DeleteRemovesCheckedFiles()
    {
        var settings = new AppSettings { ConsentAcknowledged = true };

        (MainWindow window, MainWindowViewModel vm, VmHarness harness) = ShowWindow(settings, recordings: 30);
        string folder = harness.Folder.Path;
        try
        {
            window.Width = 1020;
            window.Height = 700;
            Dispatcher.UIThread.RunJobs();
            vm.ShowRecordingsPageCommand.Execute(null);
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(30, vm.Recordings.Count);

            ListBox list = window.GetVisualDescendants().OfType<ListBox>().First(l => l.IsEffectivelyVisible);
            Point? listTop = list.TranslatePoint(new Point(0, 0), window);
            Assert.NotNull(listTop);
            foreach (string label in new[] { "Play", "Open folder", "Rename", "Delete" })
            {
                Button button = VisibleButton(window, label);
                Point? topLeft = button.TranslatePoint(new Point(0, 0), window);
                Point? bottomRight = button.TranslatePoint(new Point(button.Bounds.Width, button.Bounds.Height), window);
                Assert.NotNull(topLeft);
                Assert.NotNull(bottomRight);
                Assert.True(bottomRight!.Value.Y <= listTop!.Value.Y + 0.5,
                    $"{label} button is below the recordings list");
                AssertInsideWindow(window, button, $"{label} button");
            }

            vm.Recordings[0].IsSelected = true;
            vm.Recordings[1].IsSelected = true;
            vm.SelectedRecording = vm.Recordings[5];

            string first = vm.Recordings[0].Path;
            string second = vm.Recordings[1].Path;
            string highlighted = vm.Recordings[5].Path;
            string other = vm.Recordings[29].Path;

            vm.RequestDeleteCommand.Execute(null);
            Dispatcher.UIThread.RunJobs();
            Assert.True(vm.IsDeleteConfirmationVisible);

            TextBlock heading = window.GetVisualDescendants().OfType<TextBlock>()
                .First(t => t.IsEffectivelyVisible && t.Text == "Delete these recordings?");
            AssertInsideWindow(window, heading, "dialog heading");
            TextBlock names = window.GetVisualDescendants().OfType<TextBlock>()
                .First(t => t.IsEffectivelyVisible && (t.Text ?? string.Empty).Contains("2 recordings", StringComparison.Ordinal));
            Assert.Contains(Path.GetFileName(first), names.Text);
            Assert.Contains(Path.GetFileName(second), names.Text);
            Assert.Contains(window.GetVisualDescendants().OfType<TextBlock>(),
                t => t.IsEffectivelyVisible && t.Text == "This cannot be undone.");
            Button cancel = window.FindControl<Button>("CancelDeleteButton")!;
            Button delete = window.FindControl<Button>("ConfirmDeleteButton")!;
            Assert.True(cancel.IsEffectivelyVisible);
            Assert.True(delete.IsEffectivelyVisible);
            AssertInsideWindow(window, cancel, "Cancel button");
            AssertInsideWindow(window, delete, "Delete button");
            Assert.Same(cancel, window.FocusManager!.GetFocusedElement());

            // Enter on the focused Cancel button must not delete anything.
            window.KeyPress(Key.Enter, RawInputModifiers.None, PhysicalKey.Enter, null);
            Dispatcher.UIThread.RunJobs();
            Assert.False(vm.IsDeleteConfirmationVisible);
            Assert.True(File.Exists(first));
            Assert.True(File.Exists(second));
            Assert.Equal(30, vm.Recordings.Count);

            vm.RequestDeleteCommand.Execute(null);
            Dispatcher.UIThread.RunJobs();
            Click(window, window.FindControl<Button>("CancelDeleteButton")!);
            Assert.False(vm.IsDeleteConfirmationVisible);
            Assert.True(File.Exists(first));
            Assert.True(File.Exists(second));

            vm.RequestDeleteCommand.Execute(null);
            Dispatcher.UIThread.RunJobs();
            window.KeyPress(Key.Escape, RawInputModifiers.None, PhysicalKey.Escape, null);
            Dispatcher.UIThread.RunJobs();
            Assert.False(vm.IsDeleteConfirmationVisible);
            Assert.True(File.Exists(first));
            Assert.True(File.Exists(second));

            vm.RequestDeleteCommand.Execute(null);
            Dispatcher.UIThread.RunJobs();
            Button focusedDelete = window.FindControl<Button>("ConfirmDeleteButton")!;
            focusedDelete.Focus();
            Dispatcher.UIThread.RunJobs();
            Assert.Same(focusedDelete, window.FocusManager!.GetFocusedElement());
            window.KeyPress(Key.Enter, RawInputModifiers.None, PhysicalKey.Enter, null);
            Dispatcher.UIThread.RunJobs();
            Assert.False(vm.IsDeleteConfirmationVisible);
            Assert.False(File.Exists(first));
            Assert.False(File.Exists(second));
            Assert.True(File.Exists(highlighted));
            Assert.True(File.Exists(other));
            Assert.Equal(28, vm.Recordings.Count);
        }
        finally
        {
            Close(window, harness);
        }
    }

    [Fact]
    public async Task PendingDeleteText_ListsAtMostFiveNames_ThenAndMore()
    {
        await using var h = new VmHarness(settings: new InMemorySettingsService(new AppSettings { ConsentAcknowledged = true }));
        MainWindowViewModel vm = h.ViewModel;
        for (int i = 0; i < 7; i++)
            WriteWav(h.Folder.Path, $"2026-12-01_10-00-{i:D2}_system.wav");
        await vm.InitializeAsync();
        vm.ShowRecordingsPageCommand.Execute(null);
        string[] ordered = vm.Recordings.Select(r => r.FileName).ToArray();
        foreach (RecordingItemViewModel item in vm.Recordings)
            item.IsSelected = true;

        vm.RequestDeleteCommand.Execute(null);

        Assert.Equal("Delete these recordings?", vm.PendingDeleteHeading);
        string? text = vm.PendingDeleteFileName;
        Assert.NotNull(text);
        Assert.Contains("7 recordings", text);
        for (int i = 0; i < 5; i++)
            Assert.Contains(ordered[i], text);
        Assert.Contains("and 2 more", text);
        Assert.DoesNotContain(ordered[5], text);
        Assert.DoesNotContain(ordered[6], text);

        vm.CancelDeleteCommand.Execute(null);
        vm.Recordings[0].IsSelected = false;
        vm.Recordings[1].IsSelected = false;
        vm.Recordings[2].IsSelected = false;
        vm.Recordings[3].IsSelected = false;
        vm.Recordings[4].IsSelected = false;
        vm.Recordings[5].IsSelected = false;
        vm.Recordings[6].IsSelected = false;
        vm.SelectedRecording = vm.Recordings[0];
        vm.RequestDeleteCommand.Execute(null);
        Assert.Equal("Delete this recording?", vm.PendingDeleteHeading);
        Assert.Equal(ordered[0], vm.PendingDeleteFileName);
    }
}
