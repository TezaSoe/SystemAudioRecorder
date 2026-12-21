using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using SystemAudioRecording.App.Services;
using SystemAudioRecording.App.ViewModels;

namespace SystemAudioRecording.App;

public partial class App : Application
{
    private MainWindowViewModel? _viewModel;

    public override void Initialize()
    {
        AvaloniaXamlLoader.Load(this);
    }

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            MainWindow? window = null;
            var tray = new AvaloniaTrayIndicator(this);
            var viewModel = new MainWindowViewModel(
                BackendFactory.Create(),
                new JsonSettingsService(),
                new DesktopAppShell(() => window),
                new PlatformOutputDeviceProbe(),
                new AvaloniaUiDispatcher(),
                tray: tray);
            _viewModel = viewModel;
            window = new MainWindow(viewModel);

            viewModel.ShowMainWindowRequested += () =>
            {
                window.Show();
                if (window.WindowState == WindowState.Minimized)
                    window.WindowState = WindowState.Normal;
                window.Activate();
            };
            viewModel.QuitRequested += () => desktop.Shutdown();

            window.Closing += (_, args) =>
            {
                if (!viewModel.IsActive)
                    return;
                args.Cancel = true;
                if (viewModel.CanHideWindowWhileRecording)
                {
                    window.Hide();
                }
                else
                {
                    viewModel.NotifyTrayUnavailable();
                    window.Show();
                    window.Activate();
                }
            };

            desktop.MainWindow = window;
            desktop.Exit += async (_, _) =>
            {
                if (_viewModel is not null)
                    await _viewModel.DisposeAsync();
            };
            window.Opened += async (_, _) => await viewModel.InitializeAsync();
        }

        base.OnFrameworkInitializationCompleted();
    }
}
