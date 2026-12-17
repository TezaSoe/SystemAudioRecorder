using Avalonia.Controls;
using SystemAudioRecording.Core;

namespace SystemAudioRecording.App;

public partial class MainWindow : Window
{
    public MainWindow()
    {
        InitializeComponent();
        VersionText.Text = $"Version {AppConstants.Version}";
    }
}
