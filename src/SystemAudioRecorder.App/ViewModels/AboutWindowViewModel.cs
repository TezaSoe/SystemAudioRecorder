using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using SystemAudioRecorder.App.Services;
using TezaSoe.SystemAudioRecording.Core;

namespace SystemAudioRecorder.App.ViewModels;

public sealed partial class AboutWindowViewModel : ObservableObject
{
    private readonly IUpdateCheckService _updateCheckService;
    private readonly IAppShell _shell;
    private CancellationTokenSource? _updateCheckCancellation;

    [ObservableProperty]
    private bool _isCheckingUpdates;

    [ObservableProperty]
    private string? _updateStatus;

    public AboutWindowViewModel(IUpdateCheckService updateCheckService, IAppShell shell)
    {
        _updateCheckService = updateCheckService;
        _shell = shell;
        CheckNowCommand = new AsyncRelayCommand(CheckNowAsync, () => !IsCheckingUpdates);
        OpenReleasePageCommand = new RelayCommand(() => _shell.OpenUrl(AppConstants.ReleasesPageUrl));
        OpenRepositoryCommand = new RelayCommand(() => _shell.OpenUrl(AppConstants.RepositoryUrl));
    }

    public string WindowTitle => $"About {AppConstants.Name}";

    public string AppName => AppConstants.Name;

    public string VersionText => $"Version {AppConstants.Version}";

    public string? BuildText => BuildInfo.BuildText;

    public bool HasBuildText => !string.IsNullOrWhiteSpace(BuildText);

    public string RuntimeText => BuildInfo.RuntimeText;

    public string LicenseText => $"License: {AppConstants.License}";

    public string RepositoryUrl => AppConstants.RepositoryUrl;

    public string NetworkText =>
        "Everything stays on this computer. The app uses the network only when you click Check now in the About window. " +
        "While a recording is running, a red indicator stays visible in the app, in the window title and in the system tray where the desktop has one.";

    public string OutputText =>
        "MP3 and Opus recordings are converted automatically when you stop. The original WAV is deleted only after the converted file has been checked.";

    public bool HasUpdateStatus => !string.IsNullOrWhiteSpace(UpdateStatus);

    public IAsyncRelayCommand CheckNowCommand { get; }

    public IRelayCommand OpenReleasePageCommand { get; }

    public IRelayCommand OpenRepositoryCommand { get; }

    partial void OnIsCheckingUpdatesChanged(bool value) => CheckNowCommand.NotifyCanExecuteChanged();

    partial void OnUpdateStatusChanged(string? value) => OnPropertyChanged(nameof(HasUpdateStatus));

    private async Task CheckNowAsync()
    {
        if (IsCheckingUpdates)
            return;
        CancellationTokenSource cancellation = new();
        _updateCheckCancellation = cancellation;
        IsCheckingUpdates = true;
        UpdateStatus = "Checking…";
        try
        {
            UpdateCheckResult result = await _updateCheckService.CheckLatestAsync(cancellation.Token);
            UpdateStatus = result.Outcome switch
            {
                UpdateCheckOutcome.NewerVersionAvailable when !string.IsNullOrWhiteSpace(result.LatestVersion) =>
                    $"Newer version available: {result.LatestVersion}.",
                UpdateCheckOutcome.NewerVersionAvailable => "Newer version available.",
                UpdateCheckOutcome.UpToDate => "You have the latest version.",
                UpdateCheckOutcome.NoReleaseYet => "No release has been published yet.",
                _ => "Could not check for updates. Check your connection and try again.",
            };
        }
        catch (OperationCanceledException)
        {
        }
        finally
        {
            if (ReferenceEquals(_updateCheckCancellation, cancellation))
                _updateCheckCancellation = null;
            cancellation.Dispose();
            IsCheckingUpdates = false;
        }
    }

    public void CancelUpdateCheck()
    {
        _updateCheckCancellation?.Cancel();
    }
}
