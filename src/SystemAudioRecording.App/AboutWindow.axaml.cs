using Avalonia.Controls;
using Avalonia.Input;
using SystemAudioRecording.App.ViewModels;

namespace SystemAudioRecording.App;

public partial class AboutWindow : Window
{
    private readonly AboutWindowViewModel _viewModel;

    public AboutWindow(AboutWindowViewModel viewModel)
    {
        _viewModel = viewModel;
        InitializeComponent();
        DataContext = viewModel;
        KeyDown += OnKeyDown;
        Closed += (_, _) => _viewModel.CancelUpdateCheck();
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
