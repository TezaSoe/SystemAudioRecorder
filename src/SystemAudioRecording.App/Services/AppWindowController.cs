using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using SystemAudioRecording.App.ViewModels;

namespace SystemAudioRecording.App.Services;

public sealed class AppWindowController : IDisposable
{
    private readonly Window _window;
    private readonly MainWindowViewModel _viewModel;
    private readonly IActivatableLifetime? _lifetime;
    private bool _disposed;
    private bool _closing;
    private bool _closed;

    public AppWindowController(
        Window window,
        MainWindowViewModel viewModel,
        IActivatableLifetime? activatableLifetime = null)
    {
        _window = window;
        _viewModel = viewModel;
        _lifetime = activatableLifetime;
        _window.Closing += OnClosing;
        _window.Closed += OnClosed;
        _window.PropertyChanged += OnWindowPropertyChanged;
        _viewModel.ShowMainWindowRequested += ShowMainWindow;
        if (_lifetime is not null)
            _lifetime.Activated += OnActivated;
    }

    public event EventHandler? Closed;

    public void ShowMainWindow()
    {
        if (_closing || _closed)
            return;
        if (!_window.IsVisible)
            _window.Show();
        if (_window.WindowState == WindowState.Minimized)
            _window.WindowState = WindowState.Normal;
        _window.Activate();
    }

    public void HandleActivation(ActivationKind kind)
    {
        if (kind == ActivationKind.Reopen)
            _viewModel.RaiseShowMainWindow();
    }

    private void OnActivated(object? sender, ActivatedEventArgs e) => HandleActivation(e.Kind);

    private void OnClosing(object? sender, WindowClosingEventArgs e)
    {
        if (!_viewModel.IsActive)
        {
            _closing = true;
            return;
        }
        e.Cancel = true;
        if (_viewModel.CanHideWindowWhileRecording)
        {
            _window.Hide();
        }
        else
        {
            _viewModel.NotifyTrayUnavailable();
            ShowMainWindow();
        }
    }

    private void OnClosed(object? sender, EventArgs e)
    {
        _closed = true;
        _closing = false;
        Closed?.Invoke(this, EventArgs.Empty);
    }

    private void OnWindowPropertyChanged(object? sender, AvaloniaPropertyChangedEventArgs e)
    {
        if (e.Property == Visual.IsVisibleProperty)
            _viewModel.SetWindowVisible(_window.IsVisible);
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        _window.Closing -= OnClosing;
        _window.Closed -= OnClosed;
        _window.PropertyChanged -= OnWindowPropertyChanged;
        _viewModel.ShowMainWindowRequested -= ShowMainWindow;
        if (_lifetime is not null)
            _lifetime.Activated -= OnActivated;
    }
}
