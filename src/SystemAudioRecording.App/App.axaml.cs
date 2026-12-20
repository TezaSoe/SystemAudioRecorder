using Avalonia;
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
            _viewModel = new MainWindowViewModel(
                BackendFactory.Create(),
                new JsonSettingsService(),
                new DesktopAppShell(),
                new PlatformOutputDeviceProbe(),
                new AvaloniaUiDispatcher());
            desktop.MainWindow = new MainWindow(_viewModel);
            desktop.Exit += async (_, _) =>
            {
                if (_viewModel is not null)
                    await _viewModel.DisposeAsync();
            };
            _ = _viewModel.InitializeAsync();
        }

        base.OnFrameworkInitializationCompleted();
    }
}
