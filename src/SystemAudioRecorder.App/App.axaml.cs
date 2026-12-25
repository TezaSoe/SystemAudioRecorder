using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using SystemAudioRecorder.App.Services;
using SystemAudioRecorder.App.ViewModels;
using TezaSoe.SystemAudioRecording.Core;

namespace SystemAudioRecorder.App;

public partial class App : Application
{
    private MainWindowViewModel? _viewModel;
    private AboutWindowController? _aboutWindowController;

    internal MainWindowViewModel? ViewModel
    {
        get => _viewModel;
        set => _viewModel = value;
    }

    public override void Initialize()
    {
        Name = AppConstants.Name;
        AvaloniaXamlLoader.Load(this);
        var aboutItem = new NativeMenuItem($"About {AppConstants.Name}");
        aboutItem.Click += (_, _) => _viewModel?.ShowAbout();
        var menu = new NativeMenu();
        menu.Items.Add(aboutItem);
        NativeMenu.SetMenu(this, menu);
    }

    internal static void ConfigureDesktopLifetime(IClassicDesktopStyleApplicationLifetime desktop)
    {
        // The About window is not modal and has no owner. With the default OnLastWindowClose
        // closing About while the main window is hidden during a recording would quit the app.
        desktop.ShutdownMode = ShutdownMode.OnMainWindowClose;
    }

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            ConfigureDesktopLifetime(desktop);
            MainWindow? window = null;
            var tray = new AvaloniaTrayIndicator(this);
            var shell = new DesktopAppShell(() => window);
            var viewModel = new MainWindowViewModel(
                BackendFactory.Create(),
                new JsonSettingsService(),
                shell,
                new PlatformOutputDeviceProbe(),
                new AvaloniaUiDispatcher(),
                tray: tray);
            _viewModel = viewModel;
            _aboutWindowController = new AboutWindowController(new GitHubUpdateCheckService(), shell);
            viewModel.ShowAboutRequested += () => _aboutWindowController?.Show();
            window = new MainWindow(viewModel);
            var windowController = new AppWindowController(window, viewModel, TryGetFeature(typeof(IActivatableLifetime)) as IActivatableLifetime);
            _aboutWindowController.FollowMainWindow(windowController);
            viewModel.QuitRequested += () => desktop.Shutdown();
            desktop.ShutdownRequested += (_, args) =>
            {
                // Cmd+Q, the app menu Quit and OS shutdown requests arrive here. A recording in
                // progress is never stopped or discarded silently: ask "Stop and save" / "Cancel".
                if (!viewModel.IsActive)
                    return;
                args.Cancel = true;
                _ = viewModel.RequestQuitAsync();
            };

            desktop.MainWindow = window;
            desktop.Exit += async (_, _) =>
            {
                _aboutWindowController?.Dispose();
                if (_viewModel is not null)
                    await _viewModel.DisposeAsync();
            };
            bool initialized = false;
            window.Opened += async (_, _) =>
            {
                // Opened fires each time a hidden window is shown again (tray "Show window");
                // startup work, including crash repair, belongs to the first show only.
                if (initialized)
                    return;
                initialized = true;
                await viewModel.InitializeAsync();
            };
        }

        base.OnFrameworkInitializationCompleted();
    }
}
