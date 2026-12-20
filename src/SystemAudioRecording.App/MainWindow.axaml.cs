using Avalonia.Controls;
using SystemAudioRecording.App.ViewModels;

namespace SystemAudioRecording.App;

public partial class MainWindow : Window
{
    public MainWindow()
    {
        InitializeComponent();
    }

    public MainWindow(MainWindowViewModel viewModel) : this()
    {
        DataContext = viewModel;
    }
}
