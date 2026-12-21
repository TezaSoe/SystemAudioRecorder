using System.IO;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Platform.Storage;
using SystemAudioRecording.App.ViewModels;

namespace SystemAudioRecording.App;

public partial class MainWindow : Window
{
    public MainWindow()
    {
        InitializeComponent();
        DragDrop.SetAllowDrop(this, true);
        DragDrop.AddDragOverHandler(this, OnDragOver);
        DragDrop.AddDropHandler(this, OnDrop);
    }

    public MainWindow(MainWindowViewModel viewModel) : this()
    {
        DataContext = viewModel;
    }

    private static void OnDragOver(object? sender, DragEventArgs e)
    {
        e.DragEffects = e.DataTransfer.Contains(DataFormat.File) ? DragDropEffects.Copy : DragDropEffects.None;
        e.Handled = true;
    }

    private void OnDrop(object? sender, DragEventArgs e)
    {
        if (DataContext is not MainWindowViewModel viewModel)
            return;
        List<string> paths = [];
        foreach (IStorageItem item in e.DataTransfer.TryGetFiles() ?? [])
        {
            string? local = item.TryGetLocalPath();
            if (!string.IsNullOrWhiteSpace(local) && File.Exists(local))
                paths.Add(local);
        }
        if (paths.Count == 0)
            return;
        viewModel.OpenConverterWithFiles(paths);
        e.Handled = true;
    }
}
