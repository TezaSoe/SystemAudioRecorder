using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using SystemAudioRecording.App.Services;
using SystemAudioRecording.App.ViewModels;
using SystemAudioRecording.Core;

namespace SystemAudioRecording.App;

public partial class App : Application
{
    private MainWindowViewModel? _viewModel;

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
        NativeDock.SetMenu(this, menu);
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
            var windowController = new AppWindowController(window, viewModel, TryGetFeature(typeof(IActivatableLifetime)) as IActivatableLifetime);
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
