using SystemAudioRecording.App.ViewModels;

namespace SystemAudioRecording.App.Services;

public sealed class AboutWindowController : IDisposable
{
    private readonly IUpdateCheckService _updateCheckService;
    private readonly IAppShell _shell;
    private AboutWindow? _window;
    private bool _disposed;

    public AboutWindowController(IUpdateCheckService updateCheckService, IAppShell shell)
    {
        _updateCheckService = updateCheckService;
        _shell = shell;
    }

    public AboutWindow? Window => _window;

    public AboutWindow Show()
    {
        if (_disposed)
            throw new ObjectDisposedException(nameof(AboutWindowController));
        if (_window is not null)
        {
            if (_window.WindowState == Avalonia.Controls.WindowState.Minimized)
                _window.WindowState = Avalonia.Controls.WindowState.Normal;
            _window.Activate();
            return _window;
        }

        var viewModel = new AboutWindowViewModel(_updateCheckService, _shell);
        var window = new AboutWindow(viewModel);
        window.Closed += (_, _) =>
        {
            viewModel.CancelUpdateCheck();
            if (ReferenceEquals(_window, window))
                _window = null;
        };
        _window = window;
        window.Show();
        return window;
    }

    public void FollowMainWindow(AppWindowController mainWindowController)
    {
        mainWindowController.Closed += (_, _) => Close();
    }

    public void Close()
    {
        AboutWindow? window = _window;
        _window = null;
        window?.Close();
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        Close();
    }
}
