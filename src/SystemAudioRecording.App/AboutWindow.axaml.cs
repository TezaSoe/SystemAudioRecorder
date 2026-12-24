using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Platform;
using SystemAudioRecording.App.ViewModels;

namespace SystemAudioRecording.App;

public partial class AboutWindow : Window
{
    private const double TitleBarAndMargin = 48;
    private readonly AboutWindowViewModel _viewModel;

    public AboutWindow(AboutWindowViewModel viewModel)
    {
        _viewModel = viewModel;
        InitializeComponent();
        DataContext = viewModel;
        KeyDown += OnKeyDown;
        Opened += (_, _) => LimitHeightToWorkingArea();
        Closed += (_, _) => _viewModel.CancelUpdateCheck();
    }

    private void LimitHeightToWorkingArea()
    {
        Screen? screen = Screens.ScreenFromWindow(this) ?? Screens.Primary;
        if (screen is null)
            return;
        double scaling = screen.Scaling > 0 ? screen.Scaling : 1;
        double available = screen.WorkingArea.Height / scaling - TitleBarAndMargin;
        if (available > 0)
            ContentScroller.MaxHeight = available;
    }

    private void OnKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            e.Handled = true;
            Close();
        }
    }
}
