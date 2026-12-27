using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using SystemAudioRecorder.App.ViewModels;

namespace SystemAudioRecorder.App.Services;

public sealed class AppWindowController : IDisposable
{
    private readonly Window _window;
    private readonly MainWindowViewModel _viewModel;
    private readonly IActivatableLifetime? _lifetime;
    private static readonly TimeSpan LinuxTopmostResetDelay = TimeSpan.FromMilliseconds(150);
    private readonly TimeSpan _linuxTopmostResetDelay;
    private CancellationTokenSource? _topmostReset;
    private bool _topmostRaised;
    private bool _topmostBaseline;
    private bool _disposed;
    private bool _closing;
    private bool _closed;

    public AppWindowController(
        Window window,
        MainWindowViewModel viewModel,
        IActivatableLifetime? activatableLifetime = null,
        TimeSpan? linuxTopmostResetDelay = null)
    {
        _window = window;
        _viewModel = viewModel;
        _lifetime = activatableLifetime;
        _linuxTopmostResetDelay = linuxTopmostResetDelay ?? LinuxTopmostResetDelay;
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
        if (OperatingSystem.IsLinux())
            RaiseWithTopmostOnLinux();
    }

    private void RaiseWithTopmostOnLinux()
    {
        if (!_topmostRaised)
        {
            _topmostBaseline = _window.Topmost;
            _topmostRaised = true;
        }
        _topmostReset?.Cancel();
        _topmostReset?.Dispose();
        var reset = new CancellationTokenSource();
        _topmostReset = reset;
        _window.Topmost = true;
        _ = ResetTopmostAfterDelayAsync(reset);
    }

    private async Task ResetTopmostAfterDelayAsync(CancellationTokenSource reset)
    {
        try
        {
            await Task.Delay(_linuxTopmostResetDelay, reset.Token);
        }
        catch (OperationCanceledException)
        {
            return;
        }
        if (reset.IsCancellationRequested || _disposed || _topmostReset != reset)
            return;
        ResetTopmost();
    }

    private void ResetTopmost()
    {
        _topmostReset?.Cancel();
        _topmostReset?.Dispose();
        _topmostReset = null;
        if (!_topmostRaised)
            return;
        _topmostRaised = false;
        _window.Topmost = _topmostBaseline;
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
        ResetTopmost();
        _closed = true;
        _closing = false;
        Closed?.Invoke(this, EventArgs.Empty);
    }

    private void OnWindowPropertyChanged(object? sender, AvaloniaPropertyChangedEventArgs e)
    {
        if (e.Property == Visual.IsVisibleProperty)
        {
            _viewModel.SetWindowVisible(_window.IsVisible);
            if (!_window.IsVisible)
                ResetTopmost();
        }
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        ResetTopmost();
        _disposed = true;
        _window.Closing -= OnClosing;
        _window.Closed -= OnClosed;
        _window.PropertyChanged -= OnWindowPropertyChanged;
        _viewModel.ShowMainWindowRequested -= ShowMainWindow;
        if (_lifetime is not null)
            _lifetime.Activated -= OnActivated;
    }
}
