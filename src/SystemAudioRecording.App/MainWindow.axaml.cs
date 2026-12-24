using System.ComponentModel;
using System.IO;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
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

    private bool _wasRecordingActive;

    public MainWindow(MainWindowViewModel viewModel) : this()
    {
        DataContext = viewModel;
        _wasRecordingActive = viewModel.IsActive;
        viewModel.PropertyChanged += OnViewModelPropertyChanged;
    }

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(MainWindowViewModel.IsDeleteConfirmationVisible))
        {
            if (DataContext is MainWindowViewModel viewModel && viewModel.IsDeleteConfirmationVisible)
                Dispatcher.UIThread.Post(() =>
                {
                    if (viewModel.IsDeleteConfirmationVisible)
                        CancelDeleteButton.Focus();
                }, DispatcherPriority.Loaded);
            return;
        }
        if (e.PropertyName == nameof(MainWindowViewModel.IsActive) && DataContext is MainWindowViewModel activeVm)
        {
            bool active = activeVm.IsActive;
            if (active && !_wasRecordingActive)
                Dispatcher.UIThread.Post(() => PageScrollViewer.Offset = new Vector(0, 0), DispatcherPriority.Loaded);
            _wasRecordingActive = active;
        }
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        if (DataContext is MainWindowViewModel viewModel && viewModel.IsDeleteConfirmationVisible)
        {
            if (e.Key == Key.Escape)
            {
                viewModel.CancelDeleteCommand.Execute(null);
                e.Handled = true;
                return;
            }
            if (e.Key == Key.Enter)
            {
                if (ReferenceEquals(FocusManager?.GetFocusedElement(), ConfirmDeleteButton))
                    viewModel.ConfirmDeleteCommand.Execute(null);
                else
                    viewModel.CancelDeleteCommand.Execute(null);
                e.Handled = true;
                return;
            }
        }
        base.OnKeyDown(e);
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
