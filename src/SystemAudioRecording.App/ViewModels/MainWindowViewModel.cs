using System.Collections.ObjectModel;
using System.IO;
using SystemAudioRecording.App.Services;
using SystemAudioRecording.Core;
using SystemAudioRecording.Core.Audio;
using SystemAudioRecording.Core.Conversion;
using SystemAudioRecording.Core.Models;
using SystemAudioRecording.Core.Recording;
using SystemAudioRecording.Core.Settings;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace SystemAudioRecording.App.ViewModels;

public enum SourceChoice
{
    System,
    Application,
    None,
}

public sealed class MainWindowViewModel : ObservableObject, IAsyncDisposable
{
    private static readonly IReadOnlyList<int> Mp3Bitrates = [128, 160, 192, 256, 320];
    private static readonly IReadOnlyList<int> OpusBitrates = [64, 96, 128, 160, 192, 256];
    private static readonly IReadOnlyList<Choice<RecordingFormat>> FormatChoices =
    [
        new(RecordingFormat.Wav, "WAV (lossless)"),
        new(RecordingFormat.Mp3, "MP3"),
        new(RecordingFormat.Opus, "Opus"),
    ];

    private readonly IAudioCaptureBackend _backend;
    private readonly ISettingsService _settingsService;
    private readonly IAppShell _shell;
    private readonly IOutputDeviceProbe _outputProbe;
    private readonly IUiDispatcher _dispatcher;
    private readonly RecordingEngine _engine;
    private readonly bool _ownsEngine;
    private readonly AppSettings _settings;
    private readonly BackendAvailability _availability;

    private SourceChoice _systemSourceChoice;
    private bool _systemMicrophoneEnabled;
    private OutputDeviceInfo _outputDevice = new(null, OutputDeviceKind.Unknown);
    private RecordingState _state;
    private TimeSpan _elapsed;
    private RecordingResult? _lastResult;
    private bool _switchToMicrophoneAfterStop;
    private bool _isLoadingApps;
    private bool _isLoadingMicrophones;
    private string _appsStatus = string.Empty;
    private string _microphoneStatus = string.Empty;
    private string? _errorMessage;
    private bool _isPermissionError;
    private bool _showAudioSettingsLink;
    private bool _showMicrophoneSettingsLink;
    private string? _warningMessage;
    private string? _zeroSignalMessage;
    private string? _resultMessage;
    private string? _noticeMessage;
    private bool _showSwitchToMicrophoneOffer;

    private AudioAppInfo? _selectedApp;
    private AudioDeviceInfo? _selectedMicrophone;

    public MainWindowViewModel(
        IAudioCaptureBackend backend,
        ISettingsService settingsService,
        IAppShell shell,
        IOutputDeviceProbe outputProbe,
        IUiDispatcher? dispatcher = null,
        RecordingEngine? engine = null)
    {
        _backend = backend;
        _settingsService = settingsService;
        _shell = shell;
        _outputProbe = outputProbe;
        _dispatcher = dispatcher ?? new InlineDispatcher();
        _settings = settingsService.Load().Normalize();
        _availability = backend.Availability;
        _ownsEngine = engine is null;
        _engine = engine ?? new RecordingEngine(backend, new AudioConversionService());

        _systemSourceChoice = SourceChoice.System;
        _systemMicrophoneEnabled = _settings.MicrophoneEnabled;
        _state = _engine.State;

        OutputModes = [];
        BitrateChoices = [];
        FormatOptions = FormatChoices;

        _engine.StateChanged += state => _dispatcher.Post(() => ApplyState(state));
        _engine.StatusUpdated += status => _dispatcher.Post(() => ApplyStatus(status));
        _engine.Message += message => _dispatcher.Post(() => ApplyMessage(message));
        _engine.Completed += result => _dispatcher.Post(() => ApplyCompleted(result));

        AcceptConsentCommand = new RelayCommand(AcceptConsent, () => IsConsentRequired);
        RefreshAppsCommand = new AsyncRelayCommand(RefreshAppsAsync, () => IsRefreshAppsEnabled);
        StartCommand = new AsyncRelayCommand(StartAsync, () => CanStart);
        PauseCommand = new AsyncRelayCommand(PauseAsync, () => State == RecordingState.Recording);
        ResumeCommand = new AsyncRelayCommand(ResumeAsync, () => State == RecordingState.Paused);
        StopCommand = new AsyncRelayCommand(StopAsync, () => State is RecordingState.Recording or RecordingState.Paused);
        OpenSaveFolderCommand = new RelayCommand(OpenSaveFolder);
        OpenAudioSettingsCommand = new RelayCommand(() => _shell.OpenSystemSettings(microphone: false));
        OpenMicrophoneSettingsCommand = new RelayCommand(() => _shell.OpenSystemSettings(microphone: true));
        SwitchToMicrophoneCommand = new AsyncRelayCommand(SwitchToMicrophoneAsync, () => IsSystemAudioMode && (CanEditSettings || State is RecordingState.Recording or RecordingState.Paused));
        DismissErrorCommand = new RelayCommand(DismissMessages);
        RefreshOutputDeviceCommand = new AsyncRelayCommand(RefreshOutputDeviceAsync, () => CanEditSettings);

        UpdateOutputModeChoices();
        UpdateBitrateChoices();
        OnPropertyChanged(nameof(IsConsentRequired));
        OnPropertyChanged(nameof(SelectedSpeakerMode));
        OnPropertyChanged(nameof(IsMicrophoneMode));
        OnPropertyChanged(nameof(IsSystemAudioMode));
        OnPropertyChanged(nameof(IsScopeSystemSelected));
        OnPropertyChanged(nameof(IsScopeApplicationSelected));
        OnPropertyChanged(nameof(IsScopeNoneSelected));
        OnPropertyChanged(nameof(MicrophoneEnabled));
        OnPropertyChanged(nameof(SelectedFormatChoice));
        OnPropertyChanged(nameof(SelectedOutputModeChoice));
        OnPropertyChanged(nameof(SelectedBitrateChoice));
        OnPropertyChanged(nameof(OutputSummary));
        OnPropertyChanged(nameof(SaveFolder));
    }

    public ObservableCollection<AudioAppInfo> Apps { get; } = [];

    public ObservableCollection<AudioDeviceInfo> Microphones { get; } = [];

    public ObservableCollection<TrackLevelViewModel> Tracks { get; } = [];

    public IReadOnlyList<Choice<RecordingFormat>> FormatOptions { get; }

    public IReadOnlyList<Choice<OutputMode>> OutputModes { get; private set; }

    public IReadOnlyList<Choice<int>> BitrateChoices { get; private set; }

    public IRelayCommand AcceptConsentCommand { get; }
    public IAsyncRelayCommand RefreshAppsCommand { get; }
    public IAsyncRelayCommand StartCommand { get; }
    public IAsyncRelayCommand PauseCommand { get; }
    public IAsyncRelayCommand ResumeCommand { get; }
    public IAsyncRelayCommand StopCommand { get; }
    public IRelayCommand OpenSaveFolderCommand { get; }
    public IRelayCommand OpenAudioSettingsCommand { get; }
    public IRelayCommand OpenMicrophoneSettingsCommand { get; }
    public IAsyncRelayCommand SwitchToMicrophoneCommand { get; }
    public IRelayCommand DismissErrorCommand { get; }
    public IAsyncRelayCommand RefreshOutputDeviceCommand { get; }

    public BackendAvailability Availability => _availability;

    public bool IsBackendSupported => _availability.IsSupported;

    public string BackendNotice => _availability.IsSupported ? string.Empty : _availability.Reason ?? UnsupportedCaptureBackend.ReasonText;

    public bool HasWarningBanner => WarningMessage is not null || ZeroSignalMessage is not null;

    // Consent (R14)

    public bool IsConsentRequired => !_settings.ConsentAcknowledged;

    public bool IsConsentReminderVisible => !IsConsentRequired;

    // Speaker capture mode (R22)

    public SpeakerCaptureMode SelectedSpeakerMode
    {
        get => _settings.SpeakerCaptureMode;
        set
        {
            if (!CanEditSettings || value == _settings.SpeakerCaptureMode || !Enum.IsDefined(value))
                return;
            _settings.SpeakerCaptureMode = value;
            SaveSettings();
            ClearMessagesForModeChange();
            OnPropertyChanged();
            OnPropertyChanged(nameof(IsMicrophoneMode));
            OnPropertyChanged(nameof(IsSystemAudioMode));
            OnPropertyChanged(nameof(IsSystemAudioModeSelected));
            OnPropertyChanged(nameof(IsMicrophoneModeSelected));
            OnPropertyChanged(nameof(IsScopeSystemSelected));
            OnPropertyChanged(nameof(IsScopeApplicationSelected));
            OnPropertyChanged(nameof(IsScopeNoneSelected));
            OnPropertyChanged(nameof(MicrophoneEnabled));
            OnPropertyChanged(nameof(SelectedOutputModeChoice));
            OnPropertyChanged(nameof(OutputSummary));
            UpdateOutputModeChoices();
            RaiseInteractionStateChanged();
        }
    }

    public bool IsMicrophoneMode => _settings.SpeakerCaptureMode == SpeakerCaptureMode.Microphone;

    public bool IsSystemAudioMode => !IsMicrophoneMode;

    public bool IsModeSelectionEnabled => CanEditSettings;

    public bool IsSystemAudioModeSelected
    {
        get => IsSystemAudioMode;
        set
        {
            if (value)
                SelectedSpeakerMode = SpeakerCaptureMode.SystemAudio;
        }
    }

    public bool IsMicrophoneModeSelected
    {
        get => IsMicrophoneMode;
        set
        {
            if (value)
                SelectedSpeakerMode = SpeakerCaptureMode.Microphone;
        }
    }

    public string ModeDescription => IsMicrophoneMode
        ? "The microphone records what comes out of the speakers together with your voice, as one track. Use this when loopback capture is unavailable or silent."
        : "Records what your computer plays (or one app) directly, without the microphone hearing your speakers.";

    // System / app source

    public bool IsScopeSystemSelected
    {
        get => IsSystemAudioMode && _systemSourceChoice == SourceChoice.System;
        set
        {
            if (value) ChooseSource(SourceChoice.System);
        }
    }

    public bool IsScopeApplicationSelected
    {
        get => IsSystemAudioMode && _systemSourceChoice == SourceChoice.Application;
        set
        {
            if (value) ChooseSource(SourceChoice.Application);
        }
    }

    public bool IsScopeNoneSelected
    {
        get => IsSystemAudioMode && _systemSourceChoice == SourceChoice.None;
        set
        {
            if (value) ChooseSource(SourceChoice.None);
        }
    }

    public bool IsSystemSourceEnabled => CanEditSettings && IsSystemAudioMode;

    public bool IsSystemSourceRadioEnabled => IsSystemSourceEnabled;

    private void ChooseSource(SourceChoice choice)
    {
        if (!IsSystemSourceEnabled || _systemSourceChoice == choice)
            return;
        _systemSourceChoice = choice;
        if (choice is SourceChoice.System or SourceChoice.Application)
        {
            _settings.DefaultScope = choice == SourceChoice.System ? CaptureScope.System : CaptureScope.Application;
            SaveSettings();
        }

        NoticeMessage = null;
        OnPropertyChanged(nameof(IsScopeSystemSelected));
        OnPropertyChanged(nameof(IsScopeApplicationSelected));
        OnPropertyChanged(nameof(IsScopeNoneSelected));
        OnPropertyChanged(nameof(HasSelectedApp));
        RaiseInteractionStateChanged();
        if (choice == SourceChoice.Application && Apps.Count == 0 && !IsLoadingApps && IsBackendSupported)
            RefreshAppsCommand.Execute(null);
    }

    public ObservableCollection<AudioAppInfo> AppOptions => Apps;

    public AudioAppInfo? SelectedApp
    {
        get => _selectedApp;
        set
        {
            if (!CanEditSettings)
                return;
            if (!SetProperty(ref _selectedApp, value))
                return;
            _settings.DefaultApplicationId = value?.Id;
            SaveSettings();
            NoticeMessage = null;
            OnPropertyChanged(nameof(HasSelectedApp));
            RaiseInteractionStateChanged();
        }
    }

    public bool HasSelectedApp => _selectedApp is not null;

    public bool IsAppsEnabled => CanEditSettings && IsSystemAudioMode && _systemSourceChoice == SourceChoice.Application;

    public bool IsRefreshAppsEnabled => IsAppsEnabled && !IsLoadingApps && IsBackendSupported;

    public bool IsLoadingApps
    {
        get => _isLoadingApps;
        private set
        {
            if (SetProperty(ref _isLoadingApps, value))
            {
                RefreshAppsCommand.NotifyCanExecuteChanged();
                OnPropertyChanged(nameof(IsRefreshAppsEnabled));
            }
        }
    }

    public string AppsStatus
    {
        get => _appsStatus;
        private set
        {
            if (SetProperty(ref _appsStatus, value))
                OnPropertyChanged(nameof(HasAppsStatus));
        }
    }

    public bool HasAppsStatus => !string.IsNullOrWhiteSpace(_appsStatus);

    // Microphone

    public bool MicrophoneEnabled
    {
        get => IsMicrophoneMode || _systemMicrophoneEnabled;
        set
        {
            if (!IsSystemAudioMode || !CanEditSettings || IsMicrophoneMode || value == _systemMicrophoneEnabled)
                return;
            _systemMicrophoneEnabled = value;
            _settings.MicrophoneEnabled = value;
            SaveSettings();
            NoticeMessage = null;
            OnPropertyChanged();
            OnPropertyChanged(nameof(IsMicrophoneSelectionEnabled));
            UpdateEchoWarning();
            RaiseInteractionStateChanged();
        }
    }

    public bool IsMicrophoneToggleEnabled => IsSystemAudioMode && CanEditSettings;

    public bool IsMicrophoneSelectionEnabled => CanEditSettings && (IsMicrophoneMode || _systemMicrophoneEnabled);

    public AudioDeviceInfo? SelectedMicrophone
    {
        get => _selectedMicrophone;
        set
        {
            if (!CanEditSettings)
                return;
            if (!SetProperty(ref _selectedMicrophone, value))
                return;
            _settings.DefaultMicrophoneId = value?.Id;
            SaveSettings();
            RaiseInteractionStateChanged();
        }
    }

    public bool IsLoadingMicrophones
    {
        get => _isLoadingMicrophones;
        private set => SetProperty(ref _isLoadingMicrophones, value);
    }

    public string MicrophoneStatus
    {
        get => _microphoneStatus;
        private set
        {
            if (SetProperty(ref _microphoneStatus, value))
                OnPropertyChanged(nameof(HasMicrophoneStatus));
        }
    }

    public bool HasMicrophoneStatus => !string.IsNullOrWhiteSpace(_microphoneStatus);

    // Output mode

    public OutputMode EffectiveOutputMode => IsMicrophoneMode ? OutputMode.Mixed : _settings.OutputMode;

    public Choice<OutputMode>? SelectedOutputModeChoice
    {
        get => OutputModes.FirstOrDefault(c => c.Value == EffectiveOutputMode);
        set
        {
            if (value is null || !CanEditSettings || IsMicrophoneMode)
                return;
            if (value.Value == _settings.OutputMode)
                return;
            _settings.OutputMode = value.Value;
            SaveSettings();
            OnPropertyChanged();
            OnPropertyChanged(nameof(OutputSummary));
        }
    }

    public bool IsOutputModeEnabled => CanEditSettings;

    private void UpdateOutputModeChoices()
    {
        OutputModes = IsMicrophoneMode
            ? [new Choice<OutputMode>(OutputMode.Mixed, "Mixed track (microphone only)")]
            : [
                new Choice<OutputMode>(OutputMode.Separate, "Separate tracks"),
                new Choice<OutputMode>(OutputMode.Mixed, "One mixed track"),
                new Choice<OutputMode>(OutputMode.Both, "Separate tracks and a mix"),
            ];
        OnPropertyChanged(nameof(OutputModes));
        OnPropertyChanged(nameof(SelectedOutputModeChoice));
    }

    // Format and bitrate

    public Choice<RecordingFormat>? SelectedFormatChoice
    {
        get => FormatChoices.FirstOrDefault(c => c.Value == _settings.Format);
        set
        {
            if (value is null || !CanEditSettings || value.Value == _settings.Format)
                return;
            _settings.Format = value.Value;
            SaveSettings();
            UpdateBitrateChoices();
            OnPropertyChanged();
            OnPropertyChanged(nameof(IsMp3Selected));
            OnPropertyChanged(nameof(IsOpusSelected));
            OnPropertyChanged(nameof(IsBitrateVisible));
            OnPropertyChanged(nameof(OutputSummary));
        }
    }

    public bool IsFormatEnabled => CanEditSettings;

    public bool IsMp3Selected => _settings.Format == RecordingFormat.Mp3;

    public bool IsOpusSelected => _settings.Format == RecordingFormat.Opus;

    public bool IsBitrateVisible => IsMp3Selected || IsOpusSelected;

    public bool IsBitrateEnabled => CanEditSettings;

    public Choice<int>? SelectedBitrateChoice
    {
        get
        {
            int current = _settings.Format == RecordingFormat.Opus ? _settings.OpusBitrateKbps : _settings.Mp3BitrateKbps;
            return BitrateChoices.FirstOrDefault(c => c.Value == current) ?? BitrateChoices.FirstOrDefault();
        }
        set
        {
            if (value is null || !CanEditSettings || !IsBitrateVisible)
                return;
            if (_settings.Format == RecordingFormat.Opus)
                _settings.OpusBitrateKbps = value.Value;
            else
                _settings.Mp3BitrateKbps = value.Value;
            SaveSettings();
            OnPropertyChanged();
            OnPropertyChanged(nameof(OutputSummary));
        }
    }

    private void UpdateBitrateChoices()
    {
        IReadOnlyList<int> values = _settings.Format == RecordingFormat.Opus ? OpusBitrates : Mp3Bitrates;
        int current = _settings.Format == RecordingFormat.Opus ? _settings.OpusBitrateKbps : _settings.Mp3BitrateKbps;
        if (!values.Contains(current))
        {
            int replacement = values[values.Count / 2];
            if (_settings.Format == RecordingFormat.Opus)
                _settings.OpusBitrateKbps = replacement;
            else
                _settings.Mp3BitrateKbps = replacement;
        }

        BitrateChoices = values.Select(v => new Choice<int>(v, $"{v} kbps")).ToList();
        OnPropertyChanged(nameof(BitrateChoices));
        OnPropertyChanged(nameof(SelectedBitrateChoice));
    }

    public string OutputSummary
    {
        get
        {
            string source = IsMicrophoneMode
                ? "Microphone (acoustic)"
                : _systemSourceChoice switch
                {
                    SourceChoice.System => "Whole system",
                    SourceChoice.Application => SelectedApp?.Name ?? "One app",
                    _ => "Microphone only",
                };
            string mode = EffectiveOutputMode switch
            {
                OutputMode.Separate => "separate tracks",
                OutputMode.Mixed => "one mixed track",
                _ => "separate tracks + mix",
            };
            string format = _settings.Format switch
            {
                RecordingFormat.Mp3 => $"MP3 {_settings.Mp3BitrateKbps} kbps",
                RecordingFormat.Opus => $"Opus {_settings.OpusBitrateKbps} kbps",
                _ => "WAV 48 kHz, 16-bit stereo",
            };
            return $"{source} · {mode} · {format}";
        }
    }

    public string SaveFolder => _settings.GetEffectiveSaveFolder();

    public string SaveFolderLabel => $"Saves to {SaveFolder}";

    // Output device / echo warning (R22)

    public string OutputDeviceLabel
    {
        get
        {
            if (_outputDevice.Kind == OutputDeviceKind.Unknown)
                return string.Empty;
            string kind = _outputDevice.Kind == OutputDeviceKind.Headphones ? "Headphones" : "Speakers";
            return string.IsNullOrWhiteSpace(_outputDevice.Name) ? $"Output: {kind}" : $"Output: {kind} ({_outputDevice.Name})";
        }
    }

    public bool HasOutputDeviceLabel => !string.IsNullOrEmpty(OutputDeviceLabel);

    public bool ShowEchoWarning => IsSystemAudioMode && MicrophoneEnabled && _outputDevice.Kind == OutputDeviceKind.Speakers;

    public string EchoWarningText => "Your sound is playing through speakers. The microphone will also pick up the speaker output, which can cause echo. Wear headphones for the best result.";

    // Transport state

    public RecordingState State
    {
        get => _state;
        private set
        {
            if (!SetProperty(ref _state, value))
                return;
            RaiseTransportStateChanged();
            RaiseInteractionStateChanged();
        }
    }

    public bool CanEditSettings => State is RecordingState.Idle or RecordingState.Completed or RecordingState.Faulted;

    public bool IsActive => State is RecordingState.Starting or RecordingState.Recording or RecordingState.Paused or RecordingState.Stopping or RecordingState.Converting;

    public bool IsRecording => State == RecordingState.Recording;

    public bool IsPaused => State == RecordingState.Paused;

    public bool IsIndicatorVisible => IsActive;

    public bool IsBusyState => State is RecordingState.Starting or RecordingState.Stopping or RecordingState.Converting;

    public bool CanStart => CanEditSettings && IsBackendSupported && !IsConsentRequired;

    public string StateText => State switch
    {
        RecordingState.Idle => "Ready",
        RecordingState.Starting => "Starting…",
        RecordingState.Recording => "Recording",
        RecordingState.Paused => "Paused",
        RecordingState.Stopping => "Stopping…",
        RecordingState.Converting => "Converting…",
        RecordingState.Completed => "Saved",
        RecordingState.Faulted => "Stopped with an error",
        _ => string.Empty,
    };

    public string WindowTitle => State switch
    {
        RecordingState.Starting => $"Starting — {AppConstants.Name}",
        RecordingState.Recording => $"● Recording — {AppConstants.Name}",
        RecordingState.Paused => $"❚❚ Paused — {AppConstants.Name}",
        RecordingState.Stopping or RecordingState.Converting => $"Finishing — {AppConstants.Name}",
        _ => AppConstants.Name,
    };

    public bool HasTracks => Tracks.Count > 0;

    public TimeSpan Elapsed
    {
        get => _elapsed;
        private set
        {
            if (SetProperty(ref _elapsed, value))
                OnPropertyChanged(nameof(ElapsedText));
        }
    }

    public string ElapsedText
    {
        get
        {
            TimeSpan value = _elapsed < TimeSpan.Zero ? TimeSpan.Zero : _elapsed;
            return value.TotalHours >= 1
                ? $"{(int)value.TotalHours}:{value.Minutes:00}:{value.Seconds:00}"
                : $"{value.Minutes:00}:{value.Seconds:00}";
        }
    }

    // Banners

    public string? ErrorMessage
    {
        get => _errorMessage;
        private set
        {
            if (SetProperty(ref _errorMessage, value))
                OnPropertyChanged(nameof(HasError));
        }
    }

    public bool HasError => !string.IsNullOrEmpty(_errorMessage);

    public bool IsPermissionError
    {
        get => _isPermissionError;
        private set => SetProperty(ref _isPermissionError, value);
    }

    public bool ShowAudioSettingsLink
    {
        get => _showAudioSettingsLink;
        private set
        {
            if (SetProperty(ref _showAudioSettingsLink, value))
                OnPropertyChanged(nameof(ShowPermissionLinks));
        }
    }

    public bool ShowMicrophoneSettingsLink
    {
        get => _showMicrophoneSettingsLink;
        private set
        {
            if (SetProperty(ref _showMicrophoneSettingsLink, value))
                OnPropertyChanged(nameof(ShowPermissionLinks));
        }
    }

    public bool ShowPermissionLinks => (ShowAudioSettingsLink || ShowMicrophoneSettingsLink) && _shell.SupportsSystemSettings;

    public string? WarningMessage
    {
        get => _warningMessage;
        private set
        {
            if (SetProperty(ref _warningMessage, value))
                OnPropertyChanged(nameof(HasWarningBanner));
        }
    }

    public string? ZeroSignalMessage
    {
        get => _zeroSignalMessage;
        private set
        {
            if (SetProperty(ref _zeroSignalMessage, value))
                OnPropertyChanged(nameof(HasWarningBanner));
        }
    }

    public string? ResultMessage
    {
        get => _resultMessage;
        private set
        {
            if (SetProperty(ref _resultMessage, value))
                OnPropertyChanged(nameof(HasResult));
        }
    }

    public bool HasResult => !string.IsNullOrWhiteSpace(_resultMessage);

    public string? NoticeMessage
    {
        get => _noticeMessage;
        private set
        {
            if (SetProperty(ref _noticeMessage, value))
                OnPropertyChanged(nameof(HasNotice));
        }
    }

    public bool HasNotice => !string.IsNullOrWhiteSpace(_noticeMessage);

    public bool ShowSwitchToMicrophoneOffer
    {
        get => _showSwitchToMicrophoneOffer;
        private set
        {
            if (SetProperty(ref _showSwitchToMicrophoneOffer, value))
                OnPropertyChanged(nameof(CanOfferSwitchToMicrophone));
        }
    }

    public bool CanOfferSwitchToMicrophone => _showSwitchToMicrophoneOffer && IsSystemAudioMode;

    public string SwitchToMicrophoneLabel => State is RecordingState.Recording or RecordingState.Paused
        ? "Stop and switch to microphone mode"
        : "Switch to microphone mode";

    public RecordingResult? LastResult => _lastResult;

    // Initialization

    public async Task InitializeAsync(CancellationToken cancellationToken = default)
    {
        if (!IsBackendSupported)
            return;

        await LoadMicrophonesAsync(cancellationToken);
        if (IsSystemAudioMode && _systemSourceChoice == SourceChoice.Application)
            await RefreshAppsAsync();
        await RefreshOutputDeviceAsync();
    }

    public async Task RefreshOutputDeviceAsync()
    {
        try
        {
            OutputDeviceInfo info = await _outputProbe.GetDefaultOutputAsync();
            _outputDevice = info ?? new OutputDeviceInfo(null, OutputDeviceKind.Unknown);
        }
        catch
        {
            _outputDevice = new OutputDeviceInfo(null, OutputDeviceKind.Unknown);
        }

        OnPropertyChanged(nameof(OutputDeviceLabel));
        OnPropertyChanged(nameof(HasOutputDeviceLabel));
        UpdateEchoWarning();
    }

    private void UpdateEchoWarning()
    {
        OnPropertyChanged(nameof(ShowEchoWarning));
        OnPropertyChanged(nameof(EchoWarningText));
    }

    private async Task LoadMicrophonesAsync(CancellationToken cancellationToken = default)
    {
        if (!IsBackendSupported)
            return;
        IsLoadingMicrophones = true;
        MicrophoneStatus = "Looking for microphones…";
        try
        {
            IReadOnlyList<AudioDeviceInfo> devices = await _backend.GetMicrophonesAsync(cancellationToken);
            Microphones.Clear();
            foreach (AudioDeviceInfo device in devices)
                Microphones.Add(device);

            AudioDeviceInfo? match = null;
            if (!string.IsNullOrWhiteSpace(_settings.DefaultMicrophoneId))
                match = Microphones.FirstOrDefault(d => d.Id == _settings.DefaultMicrophoneId);
            match ??= Microphones.FirstOrDefault(d => d.IsDefault);
            match ??= Microphones.FirstOrDefault();
            _selectedMicrophone = match;
            OnPropertyChanged(nameof(SelectedMicrophone));
            MicrophoneStatus = Microphones.Count == 0
                ? "No microphone was found. Recording will try the system default microphone."
                : string.Empty;
        }
        catch (CaptureUnavailableException ex)
        {
            MicrophoneStatus = $"Microphones are unavailable: {ex.Message}";
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            MicrophoneStatus = $"Could not list microphones: {ex.Message}";
        }
        finally
        {
            IsLoadingMicrophones = false;
        }
    }

    public async Task RefreshAppsAsync()
    {
        if (!IsBackendSupported || IsLoadingApps || !CanEditSettings)
            return;
        IsLoadingApps = true;
        AppsStatus = "Looking for apps that are playing audio…";
        try
        {
            string? keepId = _selectedApp?.Id ?? _settings.DefaultApplicationId;
            IReadOnlyList<AudioAppInfo> apps = await _backend.GetActiveAppsAsync();
            Apps.Clear();
            foreach (AudioAppInfo app in apps)
                Apps.Add(app);

            AudioAppInfo? match = null;
            if (!string.IsNullOrWhiteSpace(keepId))
                match = Apps.FirstOrDefault(a => a.Id == keepId);
            match ??= Apps.FirstOrDefault(a => a.IsPlaying);
            _selectedApp = match;
            OnPropertyChanged(nameof(SelectedApp));
            OnPropertyChanged(nameof(HasSelectedApp));
            OnPropertyChanged(nameof(OutputSummary));
            AppsStatus = Apps.Count == 0
                ? "No apps are playing audio right now. Start playback in an app, then refresh."
                : Apps.Count == 1 ? "1 app is playing audio." : $"{Apps.Count} apps are playing audio.";
        }
        catch (CaptureUnavailableException ex)
        {
            AppsStatus = $"Could not list apps: {ex.Message}";
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            AppsStatus = $"Could not list apps: {ex.Message}";
        }
        finally
        {
            IsLoadingApps = false;
            RefreshAppsCommand.NotifyCanExecuteChanged();
        }
    }

    // Consent

    private void AcceptConsent()
    {
        if (_settings.ConsentAcknowledged)
            return;
        _settings.ConsentAcknowledged = true;
        SaveSettings();
        OnPropertyChanged(nameof(IsConsentRequired));
        OnPropertyChanged(nameof(IsConsentReminderVisible));
        AcceptConsentCommand.NotifyCanExecuteChanged();
        StartCommand.NotifyCanExecuteChanged();
        OnPropertyChanged(nameof(CanStart));
    }

    // Transport

    private bool ValidateBeforeStart(out string? message)
    {
        message = null;
        if (!IsBackendSupported)
        {
            message = BackendNotice;
            return false;
        }

        if (IsMicrophoneMode)
            return true;

        bool wantsMicrophone = _systemMicrophoneEnabled;
        switch (_systemSourceChoice)
        {
            case SourceChoice.Application when _selectedApp is null:
                message = Apps.Count == 0
                    ? "No app is selected. Start playback in the app you want to record, press Refresh, and choose it from the list."
                    : "Choose the app you want to record.";
                return false;
            case SourceChoice.None when !wantsMicrophone:
                message = "Choose whole system audio, one app, or turn on the microphone.";
                return false;
        }

        return true;
    }

    private RecordingRequest BuildRequest()
    {
        List<RecordingSourceRequest> sources = [];
        OutputMode outputMode;
        if (IsMicrophoneMode)
        {
            outputMode = OutputMode.Mixed;
            sources.Add(new RecordingSourceRequest(
                RecordingSourceKind.Microphone,
                MicrophoneDeviceId: _selectedMicrophone?.Id,
                MicrophoneName: _selectedMicrophone?.Name ?? "Microphone"));
        }
        else
        {
            outputMode = _settings.OutputMode;
            if (_systemSourceChoice == SourceChoice.System)
                sources.Add(new RecordingSourceRequest(RecordingSourceKind.System));
            else if (_systemSourceChoice == SourceChoice.Application && _selectedApp is { } app)
                sources.Add(new RecordingSourceRequest(RecordingSourceKind.Application, ApplicationId: app.Id, ApplicationName: app.Name));
            if (_systemMicrophoneEnabled)
                sources.Add(new RecordingSourceRequest(
                    RecordingSourceKind.Microphone,
                    MicrophoneDeviceId: _selectedMicrophone?.Id,
                    MicrophoneName: _selectedMicrophone?.Name ?? "Microphone"));
        }

        return new RecordingRequest(
            SaveFolder,
            outputMode,
            _settings.Format,
            _settings.Mp3BitrateKbps,
            _settings.OpusBitrateKbps,
            sources,
            Environment.UserName);
    }

    public async Task StartAsync()
    {
        if (!CanEditSettings)
            return;
        ClearTransientMessages();
        _switchToMicrophoneAfterStop = false;

        if (!ValidateBeforeStart(out string? validation))
        {
            ErrorMessage = validation;
            return;
        }

        RecordingRequest request = BuildRequest();
        try
        {
            await _engine.StartAsync(request);
            await RefreshOutputDeviceAsync();
        }
        catch (CaptureUnavailableException ex)
        {
            HandleStartFailure(ex.Message);
        }
        catch (RecordingFolderUnavailableException ex)
        {
            ErrorMessage = ex.Message;
        }
        catch (OperationCanceledException)
        {
        }
        catch (ArgumentException ex)
        {
            ErrorMessage = ex.Message;
        }
        catch (Exception ex)
        {
            ErrorMessage = $"Could not start recording: {ex.Message}";
        }
    }

    private void HandleStartFailure(string message)
    {
        ErrorMessage = string.IsNullOrWhiteSpace(message) ? "Could not start recording." : message;
        bool permission = message.Contains("permission", StringComparison.OrdinalIgnoreCase)
            || message.Contains("privacy", StringComparison.OrdinalIgnoreCase)
            || message.Contains("not authorized", StringComparison.OrdinalIgnoreCase);
        IsPermissionError = permission;
        if (permission)
        {
            bool mentionsMicrophone = message.Contains("microphone", StringComparison.OrdinalIgnoreCase);
            ShowMicrophoneSettingsLink = mentionsMicrophone;
            ShowAudioSettingsLink = !mentionsMicrophone;
        }

        bool usedLoopback = IsSystemAudioMode && _systemSourceChoice != SourceChoice.None;
        ShowSwitchToMicrophoneOffer = usedLoopback;
    }

    public async Task PauseAsync()
    {
        try
        {
            await _engine.PauseAsync();
        }
        catch (InvalidOperationException)
        {
        }
        catch (Exception ex)
        {
            ErrorMessage = $"Could not pause: {ex.Message}";
        }
    }

    public async Task ResumeAsync()
    {
        try
        {
            await _engine.ResumeAsync();
        }
        catch (InvalidOperationException)
        {
        }
        catch (Exception ex)
        {
            ErrorMessage = $"Could not resume: {ex.Message}";
        }
    }

    public async Task StopAsync()
    {
        try
        {
            await _engine.StopAsync();
        }
        catch (InvalidOperationException)
        {
        }
        catch (Exception ex)
        {
            ErrorMessage = $"Could not stop cleanly: {ex.Message}";
        }
    }

    private async Task SwitchToMicrophoneAsync()
    {
        if (!IsSystemAudioMode)
            return;
        if (State is RecordingState.Recording or RecordingState.Paused)
        {
            _switchToMicrophoneAfterStop = true;
            NoticeMessage = "Stopping the recording, then switching to microphone mode.";
            await StopAsync();
            return;
        }

        ErrorMessage = null;
        IsPermissionError = false;
        ShowAudioSettingsLink = false;
        ShowMicrophoneSettingsLink = false;
        ApplySpeakerMode(SpeakerCaptureMode.Microphone);
        ShowSwitchToMicrophoneOffer = false;
        NoticeMessage = "Switched to microphone mode. Press Start to record speaker output and your voice with one microphone.";
    }

    private void ApplySpeakerMode(SpeakerCaptureMode mode)
    {
        if (_settings.SpeakerCaptureMode == mode)
            return;
        _settings.SpeakerCaptureMode = mode;
        SaveSettings();
        OnPropertyChanged(nameof(SelectedSpeakerMode));
        OnPropertyChanged(nameof(IsMicrophoneMode));
        OnPropertyChanged(nameof(IsSystemAudioMode));
        OnPropertyChanged(nameof(ModeDescription));
        OnPropertyChanged(nameof(IsScopeSystemSelected));
        OnPropertyChanged(nameof(IsScopeApplicationSelected));
        OnPropertyChanged(nameof(IsScopeNoneSelected));
        OnPropertyChanged(nameof(MicrophoneEnabled));
        OnPropertyChanged(nameof(SelectedOutputModeChoice));
        OnPropertyChanged(nameof(OutputSummary));
        UpdateOutputModeChoices();
        UpdateEchoWarning();
        RaiseInteractionStateChanged();
    }

    private void ClearMessagesForModeChange()
    {
        NoticeMessage = null;
        ErrorMessage = null;
        IsPermissionError = false;
        ShowAudioSettingsLink = false;
        ShowMicrophoneSettingsLink = false;
        ShowSwitchToMicrophoneOffer = false;
        OnPropertyChanged(nameof(ModeDescription));
    }

    private void OpenSaveFolder()
    {
        string folder = SaveFolder;
        if (_lastResult?.OutputPaths is { Count: > 0 })
            folder = Path.GetDirectoryName(_lastResult.OutputPaths[0]) ?? folder;
        _shell.OpenFolder(folder);
    }

    private void DismissMessages()
    {
        ErrorMessage = null;
        IsPermissionError = false;
        ShowAudioSettingsLink = false;
        ShowMicrophoneSettingsLink = false;
        NoticeMessage = null;
        ShowSwitchToMicrophoneOffer = false;
    }

    // Engine event handlers

    private void ApplyState(RecordingState state)
    {
        State = state;
        if (state is RecordingState.Completed or RecordingState.Faulted or RecordingState.Idle)
        {
            if (_switchToMicrophoneAfterStop)
            {
                _switchToMicrophoneAfterStop = false;
                ApplySpeakerMode(SpeakerCaptureMode.Microphone);
                NoticeMessage = "Switched to microphone mode. Press Start to record speaker output and your voice with one microphone.";
            }

            if (state == RecordingState.Idle)
            {
                Tracks.Clear();
                OnPropertyChanged(nameof(HasTracks));
                Elapsed = TimeSpan.Zero;
            }

            WarningMessage = null;
            ZeroSignalMessage = null;
        }
    }

    private void ApplyStatus(RecordingStatus status)
    {
        if (State != status.State)
            State = status.State;
        Elapsed = status.Elapsed;

        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (TrackStatus track in status.Tracks)
        {
            seen.Add(track.SourceKey);
            TrackLevelViewModel? existing = Tracks.FirstOrDefault(t => t.Key == track.SourceKey);
            if (existing is null)
            {
                existing = new TrackLevelViewModel(track.SourceKey, track.DisplayName);
                Tracks.Add(existing);
            }

            existing.Update(track);
        }

        for (int i = Tracks.Count - 1; i >= 0; i--)
        {
            if (!seen.Contains(Tracks[i].Key))
                Tracks.RemoveAt(i);
        }

        OnPropertyChanged(nameof(HasTracks));

        if (_warningMessage is not null && status.Tracks.Count > 0 && status.Tracks.All(t => !t.IsSilent))
            WarningMessage = null;

        bool micZero = Tracks.Any(t => t.IsMicrophone && t.ZeroSignal);
        ZeroSignalMessage = micZero
            ? "No microphone signal for 2 seconds: the microphone is sending only zeros. On a MacBook with the lid closed, the built-in microphone is disabled. Use an external microphone or open the lid."
            : null;
    }

    private void ApplyMessage(RecordingMessage message)
    {
        if (string.IsNullOrWhiteSpace(message.Text))
            return;
        if (message.IsWarning)
        {
            WarningMessage = message.Text;
            if (IsSystemAudioMode && message.Text.Contains("No audio has been detected", StringComparison.OrdinalIgnoreCase))
                ShowSwitchToMicrophoneOffer = true;
        }
        else
        {
            NoticeMessage = message.Text;
        }
    }

    private void ApplyCompleted(RecordingResult result)
    {
        _lastResult = result;
        if (result.OutputPaths.Count > 0 || result.Succeeded)
        {
            List<string> lines = [];
            if (result.OutputPaths.Count > 0)
            {
                string folder = Path.GetDirectoryName(result.OutputPaths[0]) ?? SaveFolder;
                lines.Add($"Saved {result.OutputPaths.Count} file(s) to {folder}:");
                foreach (string path in result.OutputPaths)
                    lines.Add(Path.GetFileName(path));
            }

            if (result.ConversionErrors.Count > 0)
            {
                lines.Add("Some files could not be converted:");
                foreach (string error in result.ConversionErrors)
                    lines.Add(error);
            }

            ResultMessage = string.Join(Environment.NewLine, lines);
        }

        bool failed = !result.Succeeded || result.Error is not null;
        if (failed)
        {
            string failureText = result.Error?.Message ?? result.Message ?? "The recording ended with an error.";
            ErrorMessage = failureText;
            IsPermissionError = failureText.Contains("permission", StringComparison.OrdinalIgnoreCase);
            if (IsPermissionError)
            {
                bool mentionsMicrophone = failureText.Contains("microphone", StringComparison.OrdinalIgnoreCase);
                ShowMicrophoneSettingsLink = mentionsMicrophone;
                ShowAudioSettingsLink = !mentionsMicrophone;
            }
        }
    }

    // Helpers

    private void ClearTransientMessages()
    {
        ErrorMessage = null;
        IsPermissionError = false;
        ShowAudioSettingsLink = false;
        ShowMicrophoneSettingsLink = false;
        NoticeMessage = null;
        ResultMessage = null;
        WarningMessage = null;
        ZeroSignalMessage = null;
        ShowSwitchToMicrophoneOffer = false;
        _lastResult = null;
        OnPropertyChanged(nameof(SwitchToMicrophoneLabel));
    }

    private void SaveSettings() => _settingsService.Save(_settings);

    private void RaiseTransportStateChanged()
    {
        OnPropertyChanged(nameof(StateText));
        OnPropertyChanged(nameof(WindowTitle));
        OnPropertyChanged(nameof(IsRecording));
        OnPropertyChanged(nameof(IsPaused));
        OnPropertyChanged(nameof(IsActive));
        OnPropertyChanged(nameof(IsIndicatorVisible));
        OnPropertyChanged(nameof(IsBusyState));
        OnPropertyChanged(nameof(CanStart));
        OnPropertyChanged(nameof(SwitchToMicrophoneLabel));
        StartCommand.NotifyCanExecuteChanged();
        PauseCommand.NotifyCanExecuteChanged();
        ResumeCommand.NotifyCanExecuteChanged();
        StopCommand.NotifyCanExecuteChanged();
    }

    private void RaiseInteractionStateChanged()
    {
        OnPropertyChanged(nameof(CanEditSettings));
        OnPropertyChanged(nameof(IsModeSelectionEnabled));
        OnPropertyChanged(nameof(IsSystemSourceEnabled));
        OnPropertyChanged(nameof(IsSystemSourceRadioEnabled));
        OnPropertyChanged(nameof(IsAppsEnabled));
        OnPropertyChanged(nameof(IsRefreshAppsEnabled));
        OnPropertyChanged(nameof(IsMicrophoneToggleEnabled));
        OnPropertyChanged(nameof(IsMicrophoneSelectionEnabled));
        OnPropertyChanged(nameof(IsOutputModeEnabled));
        OnPropertyChanged(nameof(IsFormatEnabled));
        OnPropertyChanged(nameof(IsBitrateEnabled));
        OnPropertyChanged(nameof(CanOfferSwitchToMicrophone));
        OnPropertyChanged(nameof(ShowEchoWarning));
        RefreshAppsCommand.NotifyCanExecuteChanged();
        SwitchToMicrophoneCommand.NotifyCanExecuteChanged();
        RefreshOutputDeviceCommand.NotifyCanExecuteChanged();
    }

    public async ValueTask DisposeAsync()
    {
        if (_ownsEngine)
            await _engine.DisposeAsync();
    }
}
