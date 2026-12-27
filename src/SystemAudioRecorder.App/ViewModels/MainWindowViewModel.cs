using System.Collections.ObjectModel;
using System.Globalization;
using System.IO;
using SystemAudioRecorder.App.Services;
using TezaSoe.SystemAudioRecording.Core;
using TezaSoe.SystemAudioRecording.Core.Audio;
using TezaSoe.SystemAudioRecording.Core.Conversion;
using TezaSoe.SystemAudioRecording.Core.Models;
using TezaSoe.SystemAudioRecording.Core.Recording;
using TezaSoe.SystemAudioRecording.Core.Recovery;
using TezaSoe.SystemAudioRecording.Core.Settings;
using TezaSoe.SystemAudioRecording.Core.Utilities;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace SystemAudioRecorder.App.ViewModels;

public enum SourceChoice
{
    System,
    Application,
    None,
}

public enum AppSection
{
    Record,
    Recordings,
    Convert,
    Settings,
}

public sealed class MainWindowViewModel : ObservableObject, IAsyncDisposable
{
    private static readonly IReadOnlyList<int> Mp3Bitrates = [128, 160, 192, 256, 320];
    private static readonly IReadOnlyList<int> OpusBitrates = [64, 96, 128, 160, 192, 256];
    private FormatChoice[] BuildFormatOptions() =>
    [
        new(RecordingFormat.Wav, FormatLabel(RecordingFormat.Wav)),
        new(RecordingFormat.Mp3, FormatLabel(RecordingFormat.Mp3)),
        new(RecordingFormat.Opus, FormatLabel(RecordingFormat.Opus)),
    ];

    private string FormatLabel(RecordingFormat format) => format switch
    {
        RecordingFormat.Mp3 => $"MP3 — {FormatInfo.ApproximateSizePerHourText(RecordingFormat.Mp3, _settings.Mp3BitrateKbps)} at {_settings.Mp3BitrateKbps} kbps",
        RecordingFormat.Opus => $"Opus — {FormatInfo.ApproximateSizePerHourText(RecordingFormat.Opus, _settings.OpusBitrateKbps)} at {_settings.OpusBitrateKbps} kbps",
        _ => $"WAV (lossless) — {FormatInfo.ApproximateSizePerHourText(RecordingFormat.Wav, 0)}",
    };

    private readonly IAudioCaptureBackend _backend;
    private readonly ISettingsService _settingsService;
    private readonly IAppShell _shell;
    private readonly IOutputDeviceProbe _outputProbe;
    private readonly IUiDispatcher _dispatcher;
    private readonly RecordingEngine _engine;
    private readonly IAudioConversionService _conversionService;
    private readonly IRecordingLibrary _library;
    private readonly ITrayIndicator? _tray;
    private readonly RecoveryService _recovery = new();
    private readonly bool _ownsEngine;
    private readonly AppSettings _settings;
    private readonly BackendAvailability _availability;
    private AppSection _selectedSection = AppSection.Record;
    private string? _resilienceMessage;
    private string? _recoveryConversionOfferMessage;
    private readonly List<string> _recoveryConversionPaths = [];
    private RecordingFormat _recoveryConversionFormat;
    private int _recoveryConversionBitrate;
    private bool _pendingRecordingsChecked;
    private bool _hasCrashRepairPrompt;
    private bool _hasQuitConfirmation;
    private string? _crashRepairMessage;
    private bool _showChangeSaveFolderAction;
    private RecordingItemViewModel? _selectedRecording;
    private bool _isRenameVisible;
    private string _renameText = string.Empty;
    private List<RecordingItemViewModel> _pendingDeletes = [];
    private bool _isDeleteConfirmationVisible;
    private string? _recordingsMessage;
    private RecordingItemViewModel? _renameTarget;
    private bool _trayShown;
    private int _trayElapsedSeconds;
    private string? _trayUnavailableMessage;
    private bool _windowVisible = true;
    private bool _showWindowAfterStop;
    private bool _stopAndQuitRequested;
    private bool _quitRaised;

    private SourceChoice _systemSourceChoice;
    private bool _systemMicrophoneEnabled;
    private OutputDeviceInfo _outputDevice = new(null, OutputDeviceKind.Unknown);
    private RecordingState _state;
    private TimeSpan _elapsed;
    private RecordingResult? _lastResult;
    private RecordingState? _pendingTerminalState;
    private bool _switchToMicrophoneAfterStop;
    private bool _isLoadingApps;
    private bool _isLoadingMicrophones;
    private string _appsStatus = string.Empty;
    private string _microphoneStatus = string.Empty;
    private string? _errorMessage;
    private bool _isPermissionError;
    private RecordingFormat? _bitrateChoicesFormat;
    private bool? _outputModesMicrophoneMode;
    private bool _showAudioSettingsLink;
    private bool _showMicrophoneSettingsLink;
    private string? _warningMessage;
    private string? _generalWarningMessage;
    private string? _lastDiskSpaceMessage;
    private readonly Dictionary<RecordingSourceKind, string> _silenceWarnings = [];
    private static readonly TimeSpan DiskSpaceRefreshInterval = TimeSpan.FromSeconds(5);
    private readonly IDiskSpaceProvider _diskSpace;
    private readonly TimeProvider _timeProvider;
    private readonly object _diskSpaceLock = new();
    private ITimer? _diskSpaceTimer;
    private Task? _diskSpaceTask;
    private string? _diskSpaceRequestedFolder;
    private string? _diskSpaceValueFolder;
    private bool _diskSpaceFolderMissing;
    private long? _diskSpaceFreeBytes;
    private string? _diskSpaceWarningMessage;
    private string? _microphoneTooLoudWarningMessage;
    private bool _microphoneTooLoudShown;
    private bool _microphoneTooLoudWarned;
    private bool _crashRepairDismissed;
    private readonly HashSet<RecordingSourceKind> _permissionDeniedSources = [];
    private readonly Dictionary<RecordingSourceKind, string> _outageMessages = [];
    private string? _persistentResilienceMessage;
    private string? _liveRecoveryNotice;
    private bool _microphoneDeliveredSound;
    private bool _switchOfferFromSilence;
    private bool _switchOfferFromStartFailure;
    private string? _missingFolderErrorMessage;
    private List<TrackStatus> _lastTrackStatuses = [];
    private string? _zeroSignalMessage;
    private string? _resultMessage;
    private string? _noticeMessage;
    private bool _showSwitchToMicrophoneOffer;

    private AppChoice? _selectedApp;
    private MicrophoneChoice? _selectedMicrophone;
    private bool _isRebuildingApps;
    private bool _isRebuildingMicrophones;

    public MainWindowViewModel(
        IAudioCaptureBackend backend,
        ISettingsService settingsService,
        IAppShell shell,
        IOutputDeviceProbe outputProbe,
        IUiDispatcher? dispatcher = null,
        RecordingEngine? engine = null,
        ITrayIndicator? tray = null,
        IAudioConversionService? conversionService = null,
        IRecordingLibrary? recordingLibrary = null,
        IDiskSpaceProvider? diskSpace = null,
        TimeProvider? timeProvider = null)
    {
        _backend = backend;
        _settingsService = settingsService;
        _shell = shell;
        _outputProbe = outputProbe;
        _dispatcher = dispatcher ?? new InlineDispatcher();
        _tray = tray;
        _diskSpace = diskSpace ?? new DriveInfoDiskSpaceProvider();
        _timeProvider = timeProvider ?? TimeProvider.System;
        _settings = settingsService.Load().Normalize();
        _availability = backend.Availability;
        _conversionService = conversionService ?? new AudioConversionService();
        _library = recordingLibrary ?? new RecordingLibrary();
        _ownsEngine = engine is null;
        _engine = engine ?? new RecordingEngine(backend, _conversionService);
        Converter = new ConverterViewModel(_conversionService, shell, _dispatcher, SaveFolder);
        Converter.OutputCreated += path => _library.Register(path);
        Converter.SourceDeleted += path => _library.Unregister(path);
        if (backend is IAppChangeNotifier appNotifier)
            appNotifier.AppsChanged += OnAppsChanged;
        if (backend is IDeviceChangeNotifier deviceNotifier)
            deviceNotifier.DevicesChanged += OnDevicesChanged;

        _systemSourceChoice = _settings.DefaultScopeNone
            ? SourceChoice.None
            : _settings.DefaultScope == CaptureScope.Application ? SourceChoice.Application : SourceChoice.System;
        _systemMicrophoneEnabled = _settings.MicrophoneEnabled;
        _state = _engine.State;

        _engine.StateChanged += state => _dispatcher.Post(() => ApplyState(state));
        _engine.StatusUpdated += status => _dispatcher.Post(() => ApplyStatus(status));
        _engine.Message += message => _dispatcher.Post(() => ApplyMessage(message));
        _engine.Completed += result => _dispatcher.Post(() => ApplyCompleted(result, engineStopReturned: false));

        AcceptConsentCommand = new RelayCommand(AcceptConsent, () => IsConsentRequired);
        RefreshAppsCommand = new AsyncRelayCommand(RefreshAppsAsync, () => IsRefreshAppsEnabled);
        StartCommand = new AsyncRelayCommand(StartAsync, () => CanStart);
        PauseCommand = new AsyncRelayCommand(PauseAsync, () => State == RecordingState.Recording);
        ResumeCommand = new AsyncRelayCommand(ResumeAsync, () => State == RecordingState.Paused);
        StopCommand = new AsyncRelayCommand(StopAsync, () => State is RecordingState.Recording or RecordingState.Paused);
        RequestDiscardCommand = new RelayCommand(RequestDiscard, () => State is RecordingState.Recording or RecordingState.Paused);
        ConfirmDiscardCommand = new AsyncRelayCommand(ConfirmDiscardAsync, () => IsDiscardConfirmationVisible);
        CancelDiscardCommand = new RelayCommand(CancelDiscard);
        OpenSaveFolderCommand = new RelayCommand(OpenSaveFolder);
        OpenAudioSettingsCommand = new RelayCommand(() => _shell.OpenSystemSettings(microphone: false));
        OpenMicrophoneSettingsCommand = new RelayCommand(() => _shell.OpenSystemSettings(microphone: true));
        SwitchToMicrophoneCommand = new AsyncRelayCommand(SwitchToMicrophoneAsync, () => IsSystemAudioMode && (CanEditSettings || State is RecordingState.Recording or RecordingState.Paused));
        DismissErrorCommand = new RelayCommand(DismissMessages);
        RefreshOutputDeviceCommand = new AsyncRelayCommand(RefreshOutputDeviceAsync, () => CanEditSettings);
        DismissResilienceCommand = new RelayCommand(DismissResilience);
        DismissMicrophoneTooLoudWarningCommand = new RelayCommand(DismissMicrophoneTooLoudWarning);
        ShowRecordPageCommand = new RelayCommand(() => SelectedSection = AppSection.Record);
        ShowRecordingsPageCommand = new RelayCommand(ShowRecordingsPage);
        ShowConverterPageCommand = new RelayCommand(ShowConverterPage);
        ShowSettingsPageCommand = new RelayCommand(ShowSettingsPage);
        ShowAboutCommand = new RelayCommand(ShowAbout);
        RefreshRecordingsCommand = new RelayCommand(RefreshRecordings);
        PlayRecordingCommand = new RelayCommand(PlaySelectedRecording, () => SelectedRecording is not null && SelectedRecordingsCount <= 1);
        OpenRecordingFolderCommand = new RelayCommand(OpenRecordingFolder, () => SelectedRecording is not null);
        StartRenameCommand = new RelayCommand(StartRename, () => SelectedRecording is not null && SelectedRecordingsCount <= 1);
        ConfirmRenameCommand = new RelayCommand(ConfirmRename, () => IsRenameVisible);
        CancelRenameCommand = new RelayCommand(CancelRename);
        RequestDeleteCommand = new RelayCommand(RequestDelete, () => SelectedRecordingsCount > 0 || SelectedRecording is not null);
        ConfirmDeleteCommand = new RelayCommand(ConfirmDelete, () => _pendingDeletes.Count > 0);
        CancelDeleteCommand = new RelayCommand(CancelDelete);
        ConvertSelectedCommand = new AsyncRelayCommand(ConvertSelectedAsync, () => SelectedRecordings.Count > 0);
        ChooseSaveFolderCommand = new AsyncRelayCommand(ChooseSaveFolderAsync, () => CanEditSettings);
        ResetSaveFolderCommand = new RelayCommand(ResetSaveFolder, () => CanEditSettings);
        RecoverPendingCommand = new AsyncRelayCommand(RecoverPendingAsync, () => HasCrashRepairPrompt);
        DismissCrashRepairCommand = new RelayCommand(DismissCrashRepair);
        ConfirmQuitCommand = new AsyncRelayCommand(ConfirmQuitAsync, () => HasQuitConfirmation);
        CancelQuitCommand = new RelayCommand(CancelQuit);
        AcceptRecoveryConversionCommand = new RelayCommand(AcceptRecoveryConversion);
        DismissRecoveryConversionCommand = new RelayCommand(DismissRecoveryConversion);

        foreach (FormatChoice choice in BuildFormatOptions())
            FormatOptions.Add(choice);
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

    public ObservableCollection<AppChoice> Apps { get; } = [];

    public ObservableCollection<MicrophoneChoice> Microphones { get; } = [];

    public ObservableCollection<TrackLevelViewModel> Tracks { get; } = [];

    public ObservableCollection<RecordingItemViewModel> Recordings { get; } = [];

    public ConverterViewModel Converter { get; }

    public ObservableCollection<FormatChoice> FormatOptions { get; } = [];

    public ObservableCollection<Choice<OutputMode>> OutputModes { get; } = [];

    public ObservableCollection<Choice<int>> BitrateChoices { get; } = [];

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
    public IRelayCommand DismissResilienceCommand { get; }
    public IRelayCommand DismissMicrophoneTooLoudWarningCommand { get; }
    public bool HasMicrophoneTooLoudWarning => _microphoneTooLoudWarningMessage is not null;
    public IRelayCommand ShowRecordPageCommand { get; }
    public IRelayCommand ShowRecordingsPageCommand { get; }
    public IRelayCommand ShowConverterPageCommand { get; }
    public IRelayCommand ShowSettingsPageCommand { get; }
    public IRelayCommand ShowAboutCommand { get; }
    public IRelayCommand RefreshRecordingsCommand { get; }
    public IRelayCommand PlayRecordingCommand { get; }
    public IRelayCommand OpenRecordingFolderCommand { get; }
    public IRelayCommand StartRenameCommand { get; }
    public IRelayCommand ConfirmRenameCommand { get; }
    public IRelayCommand CancelRenameCommand { get; }
    public IRelayCommand RequestDeleteCommand { get; }
    public IRelayCommand ConfirmDeleteCommand { get; }
    public IRelayCommand CancelDeleteCommand { get; }
    public IAsyncRelayCommand ConvertSelectedCommand { get; }
    public IAsyncRelayCommand ChooseSaveFolderCommand { get; }
    public IRelayCommand ResetSaveFolderCommand { get; }
    public IAsyncRelayCommand RecoverPendingCommand { get; }
    public IRelayCommand DismissCrashRepairCommand { get; }
    public IAsyncRelayCommand ConfirmQuitCommand { get; }
    public IRelayCommand CancelQuitCommand { get; }
    public IRelayCommand AcceptRecoveryConversionCommand { get; }
    public IRelayCommand DismissRecoveryConversionCommand { get; }

    public event Action? ShowMainWindowRequested;
    public event Action? ShowAboutRequested;
    public event Action? QuitRequested;
    public IAsyncRelayCommand RefreshOutputDeviceCommand { get; }

    public BackendAvailability Availability => _availability;

    public bool IsBackendSupported => _availability.IsSupported;

    public string BackendNotice => _availability.IsSupported ? string.Empty : _availability.Reason ?? UnsupportedCaptureBackend.ReasonText;

    public bool HasWarningBanner => WarningMessage is not null || ZeroSignalMessage is not null;

    // Consent (R14)

    public bool IsConsentRequired => !_settings.ConsentAcknowledged;

    public bool IsConsentReminderVisible => !IsConsentRequired && !IsActive;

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
            OnPropertyChanged(nameof(OutputSummary));
            UpdateOutputModeChoices();
            RaiseInteractionStateChanged();
            if (value == SpeakerCaptureMode.SystemAudio && _systemSourceChoice == SourceChoice.Application
                && Apps.Count == 0 && !IsLoadingApps && IsBackendSupported)
                RefreshAppsCommand.Execute(null);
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
        _settings.DefaultScopeNone = choice == SourceChoice.None;
        if (choice is SourceChoice.System or SourceChoice.Application)
            _settings.DefaultScope = choice == SourceChoice.System ? CaptureScope.System : CaptureScope.Application;
        SaveSettings();

        NoticeMessage = null;
        OnPropertyChanged(nameof(OutputSummary));
        OnPropertyChanged(nameof(FormatSizeHint));
        OnPropertyChanged(nameof(IsScopeSystemSelected));
        OnPropertyChanged(nameof(IsScopeApplicationSelected));
        OnPropertyChanged(nameof(IsScopeNoneSelected));
        OnPropertyChanged(nameof(HasSelectedApp));
        OnPropertyChanged(nameof(HasAppsStatus));
        RaiseInteractionStateChanged();
        if (choice == SourceChoice.Application && Apps.Count == 0 && !IsLoadingApps && IsBackendSupported)
            RefreshAppsCommand.Execute(null);
    }

    public ObservableCollection<AppChoice> AppOptions => Apps;

    public AppChoice? SelectedApp
    {
        get => _selectedApp;
        set
        {
            if (_isRebuildingApps || !CanEditSettings)
                return;
            if (!SetProperty(ref _selectedApp, value))
                return;
            _settings.DefaultApplicationId = value?.Id;
            _settings.DefaultApplicationName = value?.Name;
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

    public bool HasAppsStatus => IsSystemAudioMode && _systemSourceChoice == SourceChoice.Application && !string.IsNullOrWhiteSpace(_appsStatus);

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

    public MicrophoneChoice? SelectedMicrophone
    {
        get => _selectedMicrophone;
        set
        {
            if (_isRebuildingMicrophones || !CanEditSettings)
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
        bool microphoneMode = IsMicrophoneMode;
        if (_outputModesMicrophoneMode == microphoneMode)
            return;
        IReadOnlyList<Choice<OutputMode>> choices = microphoneMode
            ? [new Choice<OutputMode>(OutputMode.Mixed, "Mixed track (microphone only)")]
            : [
                new Choice<OutputMode>(OutputMode.Separate, "Separate tracks"),
                new Choice<OutputMode>(OutputMode.Mixed, "One mixed track"),
                new Choice<OutputMode>(OutputMode.Both, "Separate tracks and a mix"),
            ];
        OutputModes.Clear();
        foreach (Choice<OutputMode> choice in choices)
            OutputModes.Add(choice);
        _outputModesMicrophoneMode = microphoneMode;
        OnPropertyChanged(nameof(SelectedOutputModeChoice));
    }

    public string MicrophoneModeNotice =>
        "Microphone (acoustic) mode does not work with headphones and also records room noise.";

    // Format and bitrate

    public FormatChoice? SelectedFormatChoice
    {
        get => FormatOptions.FirstOrDefault(c => c.Value == _settings.Format);
        set
        {
            if (value is null || !CanEditSettings || value.Value == _settings.Format)
                return;
            _settings.Format = value.Value;
            SaveSettings();
            UpdateBitrateChoices();
            RefreshFormatLabels();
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
            RefreshFormatLabels();
            OnPropertyChanged();
            OnPropertyChanged(nameof(OutputSummary));
        }
    }

    private void RefreshFormatLabels()
    {
        foreach (FormatChoice choice in FormatOptions)
            choice.Label = FormatLabel(choice.Value);
    }

    private void UpdateBitrateChoices()
    {
        RecordingFormat format = _settings.Format;
        if (format is not (RecordingFormat.Mp3 or RecordingFormat.Opus))
            return;
        if (_bitrateChoicesFormat == format)
            return;
        IReadOnlyList<int> values = format == RecordingFormat.Opus ? OpusBitrates : Mp3Bitrates;
        int current = format == RecordingFormat.Opus ? _settings.OpusBitrateKbps : _settings.Mp3BitrateKbps;
        if (!values.Contains(current))
        {
            int replacement = values[values.Count / 2];
            if (format == RecordingFormat.Opus)
                _settings.OpusBitrateKbps = replacement;
            else
                _settings.Mp3BitrateKbps = replacement;
        }

        BitrateChoices.Clear();
        foreach (int v in values)
            BitrateChoices.Add(new Choice<int>(v, $"{v} kbps — {FormatInfo.ApproximateSizePerHourText(format, v)}"));
        _bitrateChoicesFormat = format;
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

    public string FormatSizeHint
    {
        get
        {
            int files = EstimatedOutputFileCount();
            int bitrate = _settings.Format switch
            {
                RecordingFormat.Mp3 => _settings.Mp3BitrateKbps,
                RecordingFormat.Opus => _settings.OpusBitrateKbps,
                _ => 0,
            };
            long bytesPerHour = FormatInfo.ApproximateBytesPerHour(_settings.Format, bitrate) * files;
            string megabytes = (bytesPerHour / 1_000_000d).ToString("0", CultureInfo.InvariantCulture);
            string detail = _settings.Format switch
            {
                RecordingFormat.Mp3 => $"{_settings.Mp3BitrateKbps} kbps (MP3)",
                RecordingFormat.Opus => $"{_settings.OpusBitrateKbps} kbps (Opus)",
                _ => "48 kHz, 16-bit stereo (WAV)",
            };
            return files > 1
                ? $"About {megabytes} MB per hour for {files} files at {detail}."
                : $"About {megabytes} MB per hour at {detail}.";
        }
    }

    private int EstimatedOutputFileCount()
    {
        if (IsMicrophoneMode)
            return 1;
        int sources = (_systemSourceChoice == SourceChoice.None ? 0 : 1) + (_systemMicrophoneEnabled ? 1 : 0);
        if (sources == 0)
            sources = 1;
        return EffectiveOutputMode switch
        {
            OutputMode.Separate => sources,
            OutputMode.Both => sources + 1,
            _ => 1,
        };
    }

    public bool IsSaveFolderMissing => !Directory.Exists(SaveFolder);

    public string SaveFolderStatusText => IsSaveFolderMissing
        ? "This folder is missing. Choose another folder before recording."
        : "Recordings are saved here.";

    public bool ShowChangeSaveFolderAction
    {
        get => _showChangeSaveFolderAction;
        private set => SetProperty(ref _showChangeSaveFolderAction, value);
    }

    // Navigation

    public AppSection SelectedSection
    {
        get => _selectedSection;
        set
        {
            if (SetProperty(ref _selectedSection, value))
            {
                OnPropertyChanged(nameof(IsRecordPage));
                OnPropertyChanged(nameof(IsRecordingsPage));
                OnPropertyChanged(nameof(IsConverterPage));
                OnPropertyChanged(nameof(IsSettingsPage));
                UpdateWarningMessage();
            }
        }
    }

    private long? KnownDiskFreeBytes =>
        _diskSpaceValueFolder is not null && string.Equals(_diskSpaceValueFolder, SaveFolder, StringComparison.Ordinal)
            ? _diskSpaceFreeBytes
            : null;

    private bool IsCurrentSaveFolderMissing =>
        _diskSpaceFolderMissing
        && _diskSpaceValueFolder is not null
        && string.Equals(_diskSpaceValueFolder, SaveFolder, StringComparison.Ordinal);

    private bool IsShowingMissingFolderError =>
        _missingFolderErrorMessage is not null
        && string.Equals(ErrorMessage, _missingFolderErrorMessage, StringComparison.Ordinal);

    public bool ShowSaveFolderMissingNotice => IsCurrentSaveFolderMissing && !IsShowingMissingFolderError;

    public string? SaveFolderMissingNoticeText => ShowSaveFolderMissingNotice
        ? $"The save folder is not available: {SaveFolder}. Connect the drive or choose another folder."
        : null;

    public bool IsLowDiskSpace => KnownDiskFreeBytes is long bytes && bytes <= RecordingEngine.DefaultLowDiskWarnBytes;

    public bool ShowDiskSpaceLine => KnownDiskFreeBytes is long && !IsLowDiskSpace && !IsCurrentSaveFolderMissing;

    public bool ShowLowDiskSpaceWarning => IsLowDiskSpace;

    public string? DiskSpaceText => KnownDiskFreeBytes is long bytes && bytes > RecordingEngine.DefaultLowDiskWarnBytes
        ? BuildFreeSpaceText(bytes)
        : null;

    public string? LowDiskSpaceText => KnownDiskFreeBytes is long bytes && bytes <= RecordingEngine.DefaultLowDiskWarnBytes
        ? BuildLowDiskSpaceText(bytes)
        : null;

    public Task DiskSpaceRefreshTask
    {
        get { lock (_diskSpaceLock) return _diskSpaceTask ?? Task.CompletedTask; }
    }

    public Task RefreshDiskSpaceAsync()
    {
        string folder = SaveFolder;
        lock (_diskSpaceLock)
        {
            _diskSpaceRequestedFolder = folder;
            if (_diskSpaceTask is null || _diskSpaceTask.IsCompleted)
                _diskSpaceTask = Task.Run(DiskSpaceReadLoopAsync);
            return _diskSpaceTask;
        }
    }

    private void DiskSpaceReadLoopAsync()
    {
        while (true)
        {
            string folder;
            lock (_diskSpaceLock)
            {
                folder = _diskSpaceRequestedFolder ?? SaveFolder;
                _diskSpaceRequestedFolder = null;
            }
            bool folderExists = Directory.Exists(folder);
            long bytes;
            if (!folderExists)
            {
                bytes = long.MaxValue;
            }
            else
            {
                try
                {
                    bytes = _diskSpace.GetAvailableBytes(folder);
                }
                catch (Exception)
                {
                    bytes = long.MaxValue;
                }
            }
            lock (_diskSpaceLock)
            {
                if (_diskSpaceRequestedFolder is not null
                    && !string.Equals(_diskSpaceRequestedFolder, folder, StringComparison.Ordinal))
                    continue;
            }
            _dispatcher.Post(() => ApplyDiskSpaceReading(folder, folderExists, bytes));
            lock (_diskSpaceLock)
            {
                if (_diskSpaceRequestedFolder is null)
                {
                    _diskSpaceTask = null;
                    return;
                }
            }
        }
    }

    private void ApplyDiskSpaceReading(string folder, bool folderExists, long bytes)
    {
        if (!string.Equals(folder, SaveFolder, StringComparison.Ordinal))
            return;
        long? known = !folderExists || bytes < 0 || bytes == long.MaxValue ? null : bytes;
        bool sameFolder = string.Equals(_diskSpaceValueFolder, folder, StringComparison.Ordinal);
        if (sameFolder && _diskSpaceFolderMissing == !folderExists && _diskSpaceFreeBytes == known)
            return;
        bool wasMissing = sameFolder && _diskSpaceFolderMissing;
        _diskSpaceValueFolder = folder;
        _diskSpaceFolderMissing = !folderExists;
        _diskSpaceFreeBytes = known;
        RaiseDiskSpaceDisplayChanged();
        if (wasMissing && folderExists)
            OnSaveFolderReturned();
    }

    private void OnSaveFolderReturned()
    {
        ShowChangeSaveFolderAction = false;
        ClearMissingFolderError();
        DetectPendingRecordings(force: true);
        RefreshRecordings();
    }

    private void ClearMissingFolderError()
    {
        bool wasShowing = _missingFolderErrorMessage is { } missing
            && string.Equals(ErrorMessage, missing, StringComparison.Ordinal);
        _missingFolderErrorMessage = null;
        if (!wasShowing)
            return;
        ErrorMessage = null;
        IsPermissionError = false;
        ShowAudioSettingsLink = false;
        ShowMicrophoneSettingsLink = false;
        _switchOfferFromStartFailure = false;
        ShowSwitchToMicrophoneOffer = false;
        OnPropertyChanged(nameof(CanOfferSwitchInErrorBanner));
        if (State == RecordingState.Faulted)
            State = RecordingState.Idle;
    }

    private void OnDiskSpaceInputsChanged()
    {
        RaiseDiskSpaceDisplayChanged();
        if (_windowVisible)
            _ = RefreshDiskSpaceAsync();
    }

    private void RaiseDiskSpaceDisplayChanged()
    {
        OnPropertyChanged(nameof(IsLowDiskSpace));
        OnPropertyChanged(nameof(ShowDiskSpaceLine));
        OnPropertyChanged(nameof(ShowLowDiskSpaceWarning));
        OnPropertyChanged(nameof(DiskSpaceText));
        OnPropertyChanged(nameof(LowDiskSpaceText));
        OnPropertyChanged(nameof(ShowSaveFolderMissingNotice));
        OnPropertyChanged(nameof(SaveFolderMissingNoticeText));
        OnPropertyChanged(nameof(StateText));
        UpdateWarningMessage();
    }

    private void StartDiskSpaceTimer()
    {
        lock (_diskSpaceLock)
        {
            if (_diskSpaceTimer is not null)
                return;
            _diskSpaceTimer = _timeProvider.CreateTimer(
                _ => _ = RefreshDiskSpaceAsync(),
                null,
                DiskSpaceRefreshInterval,
                DiskSpaceRefreshInterval);
        }
    }

    private void StopDiskSpaceTimer()
    {
        ITimer? timer;
        lock (_diskSpaceLock)
        {
            timer = _diskSpaceTimer;
            _diskSpaceTimer = null;
        }
        timer?.Dispose();
    }

    private string BuildFreeSpaceText(long freeBytes)
    {
        long usable = Math.Max(0, freeBytes - RecordingEngine.DefaultLowDiskStopBytes);
        long bytesPerHour = Math.Max(1, EstimatedBytesPerHourForDisk());
        string duration;
        if (usable > bytesPerHour * 100)
        {
            duration = "more than 100 hours";
        }
        else if (usable >= bytesPerHour)
        {
            long hours = usable / bytesPerHour;
            duration = $"about {hours} {(hours == 1 ? "hour" : "hours")}";
        }
        else
        {
            long minutes = usable / Math.Max(1, bytesPerHour / 60);
            duration = minutes >= 1
                ? $"about {minutes} {(minutes == 1 ? "minute" : "minutes")}"
                : "less than a minute";
        }
        return $"Free on this disk: {FormatFreeSpaceSize(freeBytes)}, enough for {duration}";
    }

    private static string FormatFreeSpaceSize(long bytes)
    {
        if (bytes >= 1_000_000_000)
        {
            double gigabytes = Math.Floor(bytes / 100_000_000d) / 10d;
            return string.Create(CultureInfo.InvariantCulture, $"{gigabytes:0.0} GB");
        }
        return string.Create(CultureInfo.InvariantCulture, $"{bytes / 1_000_000} MB");
    }

    private static string BuildLowDiskSpaceText(long freeBytes)
    {
        long freeMegabytes = Math.Max(0, freeBytes / (1024 * 1024));
        long stopMegabytes = RecordingEngine.DefaultLowDiskStopBytes / (1024 * 1024);
        return $"Low disk space: {freeMegabytes} MB free. Recording stops automatically at {stopMegabytes} MB.";
    }

    private long EstimatedBytesPerHourForDisk()
    {
        long wavTrackBytes = FormatInfo.ApproximateBytesPerHour(RecordingFormat.Wav, 0);
        int tracks = EstimatedTrackCount();
        int wavFiles = EffectiveOutputMode switch
        {
            OutputMode.Separate => tracks,
            OutputMode.Both => tracks + 1,
            _ => tracks > 1 ? tracks + 1 : tracks,
        };
        long total = wavFiles * wavTrackBytes;
        if (_settings.Format != RecordingFormat.Wav)
        {
            int bitrate = _settings.Format == RecordingFormat.Mp3 ? _settings.Mp3BitrateKbps : _settings.OpusBitrateKbps;
            total += EstimatedOutputFileCount() * FormatInfo.ApproximateBytesPerHour(_settings.Format, bitrate);
        }
        return total;
    }

    private int EstimatedTrackCount()
    {
        if (IsMicrophoneMode)
            return 1;
        int sources = (_systemSourceChoice == SourceChoice.None ? 0 : 1) + (_systemMicrophoneEnabled ? 1 : 0);
        return sources == 0 ? 1 : sources;
    }

    private bool IsDiskWarningShownInRecordLine => IsRecordPage && _windowVisible && IsLowDiskSpace;

    public bool IsRecordPage => _selectedSection == AppSection.Record;
    public bool IsRecordingsPage => _selectedSection == AppSection.Recordings;
    public bool IsConverterPage => _selectedSection == AppSection.Convert;
    public bool IsSettingsPage => _selectedSection == AppSection.Settings;

    private void ShowRecordingsPage()
    {
        RefreshRecordings();
        SelectedSection = AppSection.Recordings;
    }

    private void ShowConverterPage()
    {
        if (string.IsNullOrWhiteSpace(Converter.OutputFolder))
            Converter.SetDefaultOutputFolder(SaveFolder);
        SelectedSection = AppSection.Convert;
    }

    public void ShowAbout()
    {
        ShowAboutRequested?.Invoke();
    }

    private void ShowSettingsPage()
    {
        SelectedSection = AppSection.Settings;
        OnPropertyChanged(nameof(SaveFolderStatusText));
        OnPropertyChanged(nameof(IsSaveFolderMissing));
        OnPropertyChanged(nameof(OutputSummary));
        OnPropertyChanged(nameof(SaveFolderLabel));
        _ = RefreshOutputDeviceAsync();
        _ = RefreshAppsAsync();
    }

    private async Task ChooseSaveFolderAsync()
    {
        if (!CanEditSettings)
            return;
        string? picked = await _shell.PickFolderAsync(SaveFolder).ConfigureAwait(true);
        if (string.IsNullOrWhiteSpace(picked))
            return;
        ApplySaveFolder(picked);
        NoticeMessage = $"Recordings will now be saved to {SaveFolder}.";
    }

    private void ResetSaveFolder()
    {
        if (!CanEditSettings)
            return;
        ApplySaveFolder(null);
        NoticeMessage = $"Save folder reset to {SaveFolder}.";
    }

    private void ApplySaveFolder(string? folder)
    {
        _settings.SaveFolder = folder;
        SaveSettings();
        if (string.IsNullOrWhiteSpace(_settings.SaveFolder))
            _settings.SaveFolder = null;
        OnPropertyChanged(nameof(SaveFolder));
        OnPropertyChanged(nameof(SaveFolderLabel));
        OnPropertyChanged(nameof(SaveFolderStatusText));
        OnPropertyChanged(nameof(IsSaveFolderMissing));
        Converter.SetDefaultOutputFolder(SaveFolder);
        if (!IsSaveFolderMissing)
        {
            ErrorMessage = null;
            IsPermissionError = false;
            ShowChangeSaveFolderAction = false;
        }
    }

    // Recordings list (R15)

    public RecordingItemViewModel? SelectedRecording
    {
        get => _selectedRecording;
        set
        {
            if (SetProperty(ref _selectedRecording, value))
            {
                SelectedRecordingChanged();
            }
        }
    }

    public string? RecordingsMessage
    {
        get => _recordingsMessage;
        private set
        {
            if (SetProperty(ref _recordingsMessage, value))
                OnPropertyChanged(nameof(HasRecordingsMessage));
        }
    }

    public bool HasRecordingsMessage => !string.IsNullOrWhiteSpace(_recordingsMessage);

    public bool HasRecordings => Recordings.Count > 0;

    public bool HasNoRecordings => Recordings.Count == 0;

    public string RecordingsSummary
    {
        get
        {
            if (!Directory.Exists(SaveFolder))
                return "Save folder is missing.";
            if (Recordings.Count == 0)
                return "No recordings in this folder yet.";
            return Recordings.Count == 1
                ? $"1 recording in {SaveFolder}"
                : $"{Recordings.Count} recordings in {SaveFolder}";
        }
    }

    public IReadOnlyList<RecordingItemViewModel> SelectedRecordings => Recordings.Where(r => r.IsSelected).ToList();

    public int SelectedRecordingsCount => Recordings.Count(r => r.IsSelected);

    public bool HasSelectedRecordings => SelectedRecordingsCount > 0;

    public string ConvertSelectedLabel => SelectedRecordingsCount == 1
        ? "Convert 1 selected"
        : $"Convert {SelectedRecordingsCount} selected";

    public bool IsRenameVisible
    {
        get => _isRenameVisible;
        private set
        {
            if (SetProperty(ref _isRenameVisible, value))
                ConfirmRenameCommand.NotifyCanExecuteChanged();
        }
    }

    public string RenameText
    {
        get => _renameText;
        set => SetProperty(ref _renameText, value);
    }

    private bool _isDiscardConfirmationVisible;
    private bool _discarding;
    private RecordingResult? _discardSuppressedResult;

    public IRelayCommand RequestDiscardCommand { get; }
    public IAsyncRelayCommand ConfirmDiscardCommand { get; }
    public IRelayCommand CancelDiscardCommand { get; }

    public bool IsDiscardConfirmationVisible
    {
        get => _isDiscardConfirmationVisible;
        private set
        {
            if (SetProperty(ref _isDiscardConfirmationVisible, value))
                ConfirmDiscardCommand.NotifyCanExecuteChanged();
        }
    }

    public bool IsDiscardAvailable => State is RecordingState.Recording or RecordingState.Paused;

    private void RequestDiscard()
    {
        if (!IsDiscardAvailable)
            return;
        IsDiscardConfirmationVisible = true;
    }

    private void CancelDiscard() => IsDiscardConfirmationVisible = false;

    public async Task ConfirmDiscardAsync()
    {
        if (!IsDiscardConfirmationVisible)
            return;
        IsDiscardConfirmationVisible = false;
        _discarding = true;
        RecordingResult? result = null;
        try
        {
            result = await _engine.StopAsync();
        }
        catch (InvalidOperationException)
        {
        }
        catch (Exception ex)
        {
            ErrorMessage = $"Could not stop cleanly: {ex.Message}";
            return;
        }
        finally
        {
            _discarding = false;
        }

        _discardSuppressedResult = result;
        if (result is not null)
        {
            List<string> errors = [];
            foreach (string path in result.OutputPaths)
            {
                _library.Unregister(path);
                try
                {
                    if (File.Exists(path))
                        File.Delete(path);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    errors.Add($"Could not delete {Path.GetFileName(path)}: {ex.Message}");
                }
            }
            if (errors.Count > 0)
                ErrorMessage = string.Join(Environment.NewLine, errors);
        }
        ResultMessage = "Recording discarded. Its files were deleted.";
        RefreshRecordings();
    }

    public bool IsDeleteConfirmationVisible
    {
        get => _isDeleteConfirmationVisible;
        private set
        {
            if (SetProperty(ref _isDeleteConfirmationVisible, value))
                ConfirmDeleteCommand.NotifyCanExecuteChanged();
        }
    }

    public string PendingDeleteHeading => _pendingDeletes.Count == 1
        ? "Delete this recording?"
        : "Delete these recordings?";

    public string? PendingDeleteFileName
    {
        get
        {
            if (_pendingDeletes.Count == 0)
                return null;
            if (_pendingDeletes.Count == 1)
                return _pendingDeletes[0].FileName;
            const int maxNames = 5;
            string names = string.Join(", ", _pendingDeletes.Take(maxNames).Select(r => r.FileName));
            int remaining = _pendingDeletes.Count - maxNames;
            if (remaining > 0)
                names += $" and {remaining} more";
            return $"{_pendingDeletes.Count} recordings: {names}";
        }
    }

    public void RefreshRecordings()
    {
        IReadOnlyList<RecordingFileInfo> files = _library.Scan(SaveFolder);
        string? selectedPath = SelectedRecording?.Path;
        Recordings.Clear();
        foreach (RecordingFileInfo file in files)
            Recordings.Add(new RecordingItemViewModel(file, OnRecordingSelectionChanged));
        SelectedRecording = selectedPath is null
            ? null
            : Recordings.FirstOrDefault(r => string.Equals(r.Path, selectedPath, StringComparison.OrdinalIgnoreCase));
        IsRenameVisible = false;
        IsDeleteConfirmationVisible = false;
        OnPropertyChanged(nameof(HasRecordings));
        OnPropertyChanged(nameof(HasNoRecordings));
        OnPropertyChanged(nameof(RecordingsSummary));
        NotifyRecordingSelectionChanged();
        RefreshRecordingsCommand.NotifyCanExecuteChanged();
    }

    private void OnRecordingSelectionChanged(RecordingItemViewModel item) => NotifyRecordingSelectionChanged();

    private void NotifyRecordingSelectionChanged()
    {
        OnPropertyChanged(nameof(SelectedRecordings));
        OnPropertyChanged(nameof(SelectedRecordingsCount));
        OnPropertyChanged(nameof(HasSelectedRecordings));
        OnPropertyChanged(nameof(ConvertSelectedLabel));
        ConvertSelectedCommand.NotifyCanExecuteChanged();
        RequestDeleteCommand.NotifyCanExecuteChanged();
        PlayRecordingCommand.NotifyCanExecuteChanged();
        StartRenameCommand.NotifyCanExecuteChanged();
    }

    private void SelectedRecordingChanged()
    {
        IsRenameVisible = false;
        IsDeleteConfirmationVisible = false;
        PlayRecordingCommand.NotifyCanExecuteChanged();
        OpenRecordingFolderCommand.NotifyCanExecuteChanged();
        StartRenameCommand.NotifyCanExecuteChanged();
        RequestDeleteCommand.NotifyCanExecuteChanged();
        OnPropertyChanged(nameof(PendingDeleteFileName));
        OnPropertyChanged(nameof(PendingDeleteHeading));
    }

    private void PlaySelectedRecording()
    {
        if (SelectedRecording is not null)
            _shell.OpenFile(SelectedRecording.Path);
    }

    private void OpenRecordingFolder()
    {
        string folder = SelectedRecording is not null
            ? Path.GetDirectoryName(SelectedRecording.Path) ?? SaveFolder
            : SaveFolder;
        _shell.OpenFolder(folder);
    }

    private void StartRename()
    {
        if (SelectedRecording is null)
            return;
        _renameTarget = SelectedRecording;
        RenameText = SelectedRecording.FileName;
        IsDeleteConfirmationVisible = false;
        IsRenameVisible = true;
        RecordingsMessage = null;
    }

    public void ConfirmRename()
    {
        RecordingItemViewModel? target = _renameTarget ?? SelectedRecording;
        if (target is null)
            return;
        string? newPath = _library.Rename(target.Path, RenameText, out string? error);
        if (newPath is null)
        {
            RecordingsMessage = error ?? "Could not rename the recording.";
            return;
        }

        IsRenameVisible = false;
        RecordingsMessage = null;
        RefreshRecordings();
        SelectedRecording = Recordings.FirstOrDefault(r => string.Equals(r.Path, newPath, StringComparison.OrdinalIgnoreCase));
    }

    private void CancelRename()
    {
        IsRenameVisible = false;
        _renameTarget = null;
    }

    private void RequestDelete()
    {
        IReadOnlyList<RecordingItemViewModel> checkedItems = SelectedRecordings;
        _pendingDeletes = checkedItems.Count > 0
            ? checkedItems.ToList()
            : SelectedRecording is not null ? [SelectedRecording] : [];
        if (_pendingDeletes.Count == 0)
            return;
        IsRenameVisible = false;
        IsDeleteConfirmationVisible = true;
        RecordingsMessage = null;
        OnPropertyChanged(nameof(PendingDeleteFileName));
        OnPropertyChanged(nameof(PendingDeleteHeading));
        ConfirmDeleteCommand.NotifyCanExecuteChanged();
    }

    public void ConfirmDelete()
    {
        if (_pendingDeletes.Count == 0)
            return;
        List<RecordingItemViewModel> targets = _pendingDeletes.ToList();
        List<string> errors = [];
        foreach (RecordingItemViewModel target in targets)
        {
            if (!_library.Delete(target.Path, out string? error))
                errors.Add(error ?? $"Could not delete {target.FileName}.");
        }

        IsDeleteConfirmationVisible = false;
        _pendingDeletes = [];
        ConfirmDeleteCommand.NotifyCanExecuteChanged();
        SelectedRecording = null;
        RecordingsMessage = errors.Count == 0 ? null : string.Join(Environment.NewLine, errors);
        RefreshRecordings();
    }

    private void CancelDelete()
    {
        IsDeleteConfirmationVisible = false;
        _pendingDeletes = [];
        ConfirmDeleteCommand.NotifyCanExecuteChanged();
        OnPropertyChanged(nameof(PendingDeleteFileName));
        OnPropertyChanged(nameof(PendingDeleteHeading));
    }

    private async Task ConvertSelectedAsync()
    {
        IReadOnlyList<RecordingItemViewModel> selected = SelectedRecordings;
        if (selected.Count == 0)
            return;
        string[] paths = selected.Select(r => r.Path).ToArray();
        List<string> missing = paths.Where(p => !File.Exists(p)).ToList();
        if (missing.Count > 0)
        {
            RecordingsMessage = "One or more selected recordings no longer exist. Refresh the list.";
            RefreshRecordings();
            return;
        }

        OpenConverterWithFiles(paths);
    }

    public void OpenConverterWithFiles(IEnumerable<string> paths)
    {
        string[] valid = paths.Where(p => !string.IsNullOrWhiteSpace(p) && File.Exists(p)).ToArray();
        if (valid.Length == 0)
            return;
        SelectedSection = AppSection.Convert;
        if (string.IsNullOrWhiteSpace(Converter.OutputFolder))
            Converter.SetDefaultOutputFolder(SaveFolder);
        Converter.AddFiles(valid);
    }

    // Resilience notices (R17, R18, R19)

    public string? ResilienceMessage
    {
        get => _resilienceMessage;
        private set
        {
            if (SetProperty(ref _resilienceMessage, value))
                OnPropertyChanged(nameof(HasResilienceMessage));
        }
    }

    public bool HasResilienceMessage => !string.IsNullOrWhiteSpace(_resilienceMessage);

    private void DismissResilience()
    {
        _persistentResilienceMessage = null;
        _outageMessages.Clear();
        RefreshResilienceMessage();
    }

    private void SetPersistentResilience(string? message)
    {
        _persistentResilienceMessage = message;
        RefreshResilienceMessage();
    }

    private void ClearLiveOutageNotices()
    {
        _outageMessages.Clear();
        RefreshResilienceMessage();
        if (_liveRecoveryNotice is not null
            && string.Equals(NoticeMessage, _liveRecoveryNotice, StringComparison.Ordinal))
            NoticeMessage = null;
        _liveRecoveryNotice = null;
    }

    private void RefreshResilienceMessage()
    {
        var parts = new List<string>();
        if (!string.IsNullOrWhiteSpace(_persistentResilienceMessage))
            parts.Add(_persistentResilienceMessage);
        foreach (string outage in _outageMessages.Values)
        {
            if (!parts.Contains(outage))
                parts.Add(outage);
        }
        ResilienceMessage = parts.Count == 0 ? null : string.Join(Environment.NewLine, parts);
    }

    // Crash repair prompt

    public bool HasCrashRepairPrompt
    {
        get => _hasCrashRepairPrompt;
        private set
        {
            if (SetProperty(ref _hasCrashRepairPrompt, value))
            {
                OnPropertyChanged(nameof(HasNoCrashRepairPrompt));
                RecoverPendingCommand.NotifyCanExecuteChanged();
            }
        }
    }

    public bool HasNoCrashRepairPrompt => !HasCrashRepairPrompt;

    public string? CrashRepairMessage
    {
        get => _crashRepairMessage;
        private set => SetProperty(ref _crashRepairMessage, value);
    }

    public string? RecoveryConversionOfferMessage
    {
        get => _recoveryConversionOfferMessage;
        private set
        {
            if (SetProperty(ref _recoveryConversionOfferMessage, value))
                OnPropertyChanged(nameof(HasRecoveryConversionOffer));
        }
    }

    public bool HasRecoveryConversionOffer => !string.IsNullOrWhiteSpace(_recoveryConversionOfferMessage);

    private void DetectPendingRecordings(bool force = false)
    {
        // Showing the window again or re-running initialization must not reopen a prompt the
        // user already dismissed or repaired. When the save folder comes back (force), check
        // again: dismissed manifests were renamed and repaired ones deleted, so only a new
        // interrupted recording can be found.
        if (!force && (_crashRepairDismissed || _pendingRecordingsChecked))
            return;
        _pendingRecordingsChecked = true;
        try
        {
            var store = new PendingRecordingStore(SaveFolder);
            string? activeManifestId = _engine.ActiveManifestId;
            IReadOnlyList<(string Path, RecordingManifest Manifest)> pending = store.LoadAll()
                .Where(p => activeManifestId is null || p.Manifest.Id != activeManifestId)
                .ToList();
            if (pending.Count == 0)
                return;
            HasCrashRepairPrompt = true;
            if (ResultMessage is not null && ResultMessage.StartsWith("Recovered ", StringComparison.Ordinal))
                ResultMessage = null;
            CrashRepairMessage = pending.Count == 1
                ? "A previous recording did not finish. Repair it now to recover the audio?"
                : $"{pending.Count} previous recordings did not finish. Repair them now to recover the audio?";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }

    public async Task RecoverPendingAsync()
    {
        try
        {
            RecoverySummary summary = await _recovery.RecoverPendingAsync(
                SaveFolder, _conversionService, excludeManifestId: _engine.ActiveManifestId).ConfigureAwait(true);
            if (summary.Recovered.Count > 0)
            {
                _crashRepairDismissed = true;
                HasCrashRepairPrompt = false;
                CrashRepairMessage = null;
                List<string> paths = summary.Recovered.SelectMany(r =>
                    r.Outcome.FinalOutputPaths.Count > 0 ? r.Outcome.FinalOutputPaths : r.Outcome.WavOutputPaths).ToList();
                _library.RegisterAll(paths);
                List<string> names = paths.Select(Path.GetFileName).Where(n => n is not null).Select(n => n!).ToList();
                ClearMissingFolderError();
                if (summary.Errors.Count == 0)
                {
                    SetPersistentResilience(null);
                    string folder = paths.Count > 0 ? Path.GetDirectoryName(paths[0]) ?? SaveFolder : SaveFolder;
                    string label = paths.Count == 1 ? "file" : "files";
                    ResultMessage = $"Recovered {paths.Count} {label} to {folder}:{Environment.NewLine}{string.Join(Environment.NewLine, names)}";
                }
                else
                {
                    SetPersistentResilience(
                        $"Recovered unfinished recording: {string.Join(", ", names)}. Some steps reported: {string.Join("; ", summary.Errors.Select(DedupeMessage))}");
                }
                if (State == RecordingState.Faulted)
                    State = RecordingState.Idle;
            }
            else if (summary.Errors.Count > 0)
            {
                SetPersistentResilience($"Could not repair the unfinished recording: {string.Join("; ", summary.Errors.Select(DedupeMessage))}");
                CrashRepairMessage = "Nothing could be recovered from the unfinished recording. Dismiss to stop this prompt at startup.";
                HasCrashRepairPrompt = true;
            }
            else
            {
                HasCrashRepairPrompt = false;
                CrashRepairMessage = null;
                SetPersistentResilience("Nothing could be repaired from the unfinished recording.");
            }

            List<RecoveredRecording> needConversion = summary.Recovered
                .Where(r => r.Outcome.NeedsConversion && r.Outcome.WavOutputPaths.Count > 0)
                .ToList();
            if (needConversion.Count > 0)
            {
                _recoveryConversionPaths.Clear();
                foreach (RecoveredRecording recovered in needConversion)
                    _recoveryConversionPaths.AddRange(recovered.Outcome.WavOutputPaths);
                _recoveryConversionFormat = needConversion[0].OriginalFormat;
                _recoveryConversionBitrate = needConversion[0].BitrateKbps;
                string formatName = _recoveryConversionFormat == RecordingFormat.Mp3 ? "MP3" : "Opus";
                RecoveryConversionOfferMessage =
                    $"The repaired recording was saved as WAV. Convert it to {formatName} ({_recoveryConversionBitrate} kbps) now?";
            }

            RefreshRecordings();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or InvalidOperationException)
        {
            CrashRepairMessage = $"Could not repair the unfinished recording: {ex.Message}";
        }
    }

    private void AcceptRecoveryConversion()
    {
        if (_recoveryConversionPaths.Count == 0)
            return;
        string[] paths = _recoveryConversionPaths.ToArray();
        RecordingFormat format = _recoveryConversionFormat;
        int bitrate = _recoveryConversionBitrate;
        DismissRecoveryConversion();
        OpenConverterWithFiles(paths);
        Choice<RecordingFormat>? formatChoice = Converter.TargetFormatChoices.FirstOrDefault(c => c.Value == format);
        if (formatChoice is not null)
            Converter.SelectedTargetFormat = formatChoice;
        Choice<int>? bitrateChoice = Converter.BitrateChoices.FirstOrDefault(c => c.Value == bitrate);
        if (bitrateChoice is not null)
            Converter.SelectedBitrate = bitrateChoice;
    }

    private void DismissRecoveryConversion()
    {
        RecoveryConversionOfferMessage = null;
        _recoveryConversionPaths.Clear();
    }

    private void DismissCrashRepair()
    {
        _crashRepairDismissed = true;
        HasCrashRepairPrompt = false;
        CrashRepairMessage = null;
        try
        {
            new PendingRecordingStore(SaveFolder).DismissAll(_engine.ActiveManifestId);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }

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
            UpdateTrayIndicator();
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
        RecordingState.Idle => IsCurrentSaveFolderMissing ? "Save folder not available" : "Ready",
        RecordingState.Starting => "Starting…",
        RecordingState.Recording => "Recording",
        RecordingState.Paused => "Paused",
        RecordingState.Stopping => "Stopping…",
        RecordingState.Converting => "Converting…",
        RecordingState.Completed => IsCurrentSaveFolderMissing ? "Save folder not available" : "Saved",
        RecordingState.Faulted => "Stopped with an error",
        _ => string.Empty,
    };

    public string AppName => AppConstants.Name;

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
            {
                OnPropertyChanged(nameof(HasError));
                OnPropertyChanged(nameof(ShowSaveFolderMissingNotice));
                OnPropertyChanged(nameof(SaveFolderMissingNoticeText));
                OnPropertyChanged(nameof(ShowDiskSpaceLine));
            }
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
            {
                OnPropertyChanged(nameof(CanOfferSwitchToMicrophone));
                OnPropertyChanged(nameof(CanOfferSwitchInErrorBanner));
            }
        }
    }

    public bool CanOfferSwitchInErrorBanner => _switchOfferFromStartFailure && CanOfferSwitchToMicrophone;

    // The microphone fallback is not offered when the output is headphones.
    public bool CanOfferSwitchToMicrophone => _showSwitchToMicrophoneOffer && IsSystemAudioMode
        && _outputDevice.Kind != OutputDeviceKind.Headphones;

    public string SwitchToMicrophoneLabel => State is RecordingState.Recording or RecordingState.Paused
        ? "Stop and switch to microphone mode"
        : "Switch to microphone mode";

    public RecordingResult? LastResult => _lastResult;

    // Initialization

    public async Task InitializeAsync(CancellationToken cancellationToken = default)
    {
        ShowChangeSaveFolderAction = IsSaveFolderMissing;
        DetectPendingRecordings();
        RefreshRecordings();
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
        OnPropertyChanged(nameof(CanOfferSwitchToMicrophone));
        OnPropertyChanged(nameof(CanOfferSwitchInErrorBanner));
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
            MicrophoneChoice? running = !CanEditSettings ? _selectedMicrophone : null;
            MicrophoneChoice? previous = _selectedMicrophone;
            string? savedId = _settings.DefaultMicrophoneId;
            _isRebuildingMicrophones = true;
            try
            {
                // Update the entries in place so the box keeps its selection and shows fresh names.
                List<MicrophoneChoice> desired = [];
                MicrophoneChoice? runningChoice = null;
                foreach (AudioDeviceInfo device in devices)
                {
                    MicrophoneChoice? existing = Microphones.FirstOrDefault(d => d.Id == device.Id);
                    if (existing is null)
                        existing = new MicrophoneChoice(device);
                    else
                        existing.Update(device);
                    desired.Add(existing);
                    if (running is not null && existing.Id == running.Id)
                        runningChoice = existing;
                }
                if (running is not null && runningChoice is null)
                {
                    desired.Insert(0, running);
                    runningChoice = running;
                }
                SyncInPlace(Microphones, desired, d => d.Id);

                AudioDeviceInfo? freshDefault = devices.FirstOrDefault(d => d.IsDefault);
                MicrophoneChoice? match;
                if (running is not null)
                {
                    // The running microphone stays selected and shown even when it left the list.
                    match = runningChoice ?? Microphones.FirstOrDefault(d => d.Id == running.Id) ?? running;
                }
                else if (!string.IsNullOrWhiteSpace(savedId))
                {
                    match = Microphones.FirstOrDefault(d => d.Id == savedId);
                    match ??= freshDefault is null ? null : Microphones.FirstOrDefault(d => d.Id == freshDefault.Id);
                    match ??= Microphones.FirstOrDefault();
                }
                else
                {
                    match = previous is null ? null : Microphones.FirstOrDefault(d => d.Id == previous.Id);
                    match ??= freshDefault is null ? null : Microphones.FirstOrDefault(d => d.Id == freshDefault.Id);
                    match ??= Microphones.FirstOrDefault();
                }
                _selectedMicrophone = match;
            }
            finally
            {
                _isRebuildingMicrophones = false;
            }
            OnPropertyChanged(nameof(SelectedMicrophone));
            MicrophoneStatus = Microphones.Count == 0
                ? "No microphone was found. Recording will try the system default microphone."
                : !string.IsNullOrWhiteSpace(savedId) && _selectedMicrophone is not null && _selectedMicrophone.Id != savedId
                    ? $"The saved microphone is not connected. Using \"{_selectedMicrophone.Name}\"."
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

    private void OnDevicesChanged()
    {
        _dispatcher.Post(async () =>
        {
            if (!IsBackendSupported)
                return;
            await LoadMicrophonesAsync();
            await RefreshOutputDeviceAsync();
        });
    }

    private void OnAppsChanged()
    {
        _dispatcher.Post(async () =>
        {
            if (IsLoadingApps || !IsAppsRefreshRelevant)
                return;
            await RefreshAppsAsync();
        });
    }

    // The app list stays live while recording, but never changes the recorded source or saved selection.
    private bool IsAppsRefreshRelevant => IsBackendSupported && IsSystemAudioMode
        && (CanEditSettings || _systemSourceChoice == SourceChoice.Application);

    private static string SavedApplicationFallbackName(string id) =>
        id.StartsWith("pulse:", StringComparison.Ordinal)
            ? Uri.UnescapeDataString(id["pulse:".Length..])
            : id;

    public async Task RefreshAppsAsync()
    {
        if (!IsAppsRefreshRelevant || IsLoadingApps)
            return;
        IsLoadingApps = true;
        AppsStatus = "Looking for apps that are playing audio…";
        try
        {
            AppChoice? previous = _selectedApp;
            string? keepId = _selectedApp?.Id ?? _settings.DefaultApplicationId;
            IReadOnlyList<AudioAppInfo> apps = await _backend.GetActiveAppsAsync();
            _isRebuildingApps = true;
            try
            {
                // Keep the observable items already in the list and update their values from the fresh list.
                List<AppChoice> desired = [];
                foreach (AudioAppInfo app in apps)
                {
                    AppChoice choice = Apps.FirstOrDefault(a => a.Id == app.Id) ?? new AppChoice(app);
                    choice.Update(app);
                    desired.Add(choice);
                }
                if (!string.IsNullOrWhiteSpace(keepId) && !desired.Any(a => a.Id == keepId))
                {
                    string? keepName = previous is not null && previous.Id == keepId
                        ? previous.Name
                        : _settings.DefaultApplicationName;
                    if (string.IsNullOrWhiteSpace(keepName))
                        keepName = SavedApplicationFallbackName(keepId);
                    AppChoice kept = previous is not null && previous.Id == keepId
                        ? previous
                        : new AppChoice(new AudioAppInfo(keepId, keepName, "Not playing audio right now", 0, false));
                    if (CanEditSettings)
                        kept.MarkNotPlaying();
                    desired.Insert(0, kept);
                }
                SyncInPlace(Apps, desired, a => a.Id);

                AppChoice? match = null;
                if (!string.IsNullOrWhiteSpace(keepId))
                    match = Apps.FirstOrDefault(a => a.Id == keepId);
                if (CanEditSettings)
                    match ??= Apps.FirstOrDefault(a => a.IsPlaying);
                _selectedApp = match;
            }
            finally
            {
                _isRebuildingApps = false;
            }
            OnPropertyChanged(nameof(SelectedApp));
            OnPropertyChanged(nameof(HasSelectedApp));
            OnPropertyChanged(nameof(OutputSummary));
            int playingCount = apps.Count(a => a.IsPlaying);
            AppsStatus = playingCount == 0
                ? "No apps are playing audio right now. Start playback in an app, then refresh."
                : playingCount == 1 ? "1 app is playing audio." : $"{playingCount} apps are playing audio.";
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

    private static void SyncInPlace<T>(ObservableCollection<T> target, IReadOnlyList<T> desired, Func<T, string> idOf)
    {
        HashSet<string> desiredIds = new(desired.Select(idOf), StringComparer.Ordinal);
        for (int i = target.Count - 1; i >= 0; i--)
        {
            if (!desiredIds.Contains(idOf(target[i])))
                target.RemoveAt(i);
        }
        for (int i = 0; i < desired.Count; i++)
        {
            string id = idOf(desired[i]);
            if (target.Any(item => idOf(item) == id))
                continue;
            target.Insert(Math.Min(i, target.Count), desired[i]);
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

        if (IsSaveFolderMissing)
        {
            ShowChangeSaveFolderAction = true;
            message = $"The save folder does not exist: {SaveFolder}. Choose another folder, then press Start again.";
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
            EnsureWindowReachable();
            return;
        }

        if (IsMicrophoneMode || _systemMicrophoneEnabled)
        {
            // A microphone may have been unplugged since the last refresh: reload once and use the default.
            await LoadMicrophonesAsync();
        }

        RecordingRequest request = BuildRequest();
        try
        {
            await _engine.StartAsync(request);
            await RefreshOutputDeviceAsync();
        }
        catch (CaptureUnavailableException ex)
        {
            HandleStartFailure(ex);
        }
        catch (RecordingFolderUnavailableException ex)
        {
            ErrorMessage = ex.Message;
            ShowChangeSaveFolderAction = true;
            EnsureWindowReachable();
        }
        catch (OperationCanceledException)
        {
        }
        catch (ArgumentException ex)
        {
            ErrorMessage = ex.Message;
            EnsureWindowReachable();
        }
        catch (Exception ex)
        {
            ErrorMessage = $"Could not start recording: {ex.Message}";
            EnsureWindowReachable();
        }
    }

    private void HandleStartFailure(CaptureUnavailableException exception)
    {
        string message = exception.Message;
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

        bool canOffer = IsSystemAudioMode
            && _systemSourceChoice != SourceChoice.None
            && exception.SourceKind != RecordingSourceKind.Microphone
            && _outputDevice.Kind != OutputDeviceKind.Headphones;
        _switchOfferFromSilence = false;
        _switchOfferFromStartFailure = canOffer;
        ShowSwitchToMicrophoneOffer = canOffer;
        OnPropertyChanged(nameof(CanOfferSwitchInErrorBanner));
        EnsureWindowReachable();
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
        RecordingResult? result = null;
        try
        {
            result = await _engine.StopAsync();
        }
        catch (InvalidOperationException)
        {
            ResetStopRequests();
            EnsureWindowReachable();
        }
        catch (Exception ex)
        {
            ErrorMessage = $"Could not stop cleanly: {ex.Message}";
            ResetStopRequests();
            ShowMainWindowRequested?.Invoke();
        }
        if (result is not null)
            ApplyCompleted(result, engineStopReturned: true);
    }

    private void ResetStopRequests()
    {
        _stopAndQuitRequested = false;
        _showWindowAfterStop = false;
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
        _missingFolderErrorMessage = null;
        _switchOfferFromSilence = false;
        _switchOfferFromStartFailure = false;
        ApplySpeakerMode(SpeakerCaptureMode.Microphone);
        ShowSwitchToMicrophoneOffer = false;
        OnPropertyChanged(nameof(CanOfferSwitchInErrorBanner));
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
        OnPropertyChanged(nameof(HasAppsStatus));
        OnPropertyChanged(nameof(MicrophoneEnabled));
        OnPropertyChanged(nameof(OutputSummary));
        UpdateOutputModeChoices();
        UpdateEchoWarning();
        RaiseInteractionStateChanged();
        if (mode == SpeakerCaptureMode.SystemAudio && _systemSourceChoice == SourceChoice.Application
            && Apps.Count == 0 && !IsLoadingApps && IsBackendSupported)
            RefreshAppsCommand.Execute(null);
    }

    private void ClearMessagesForModeChange()
    {
        NoticeMessage = null;
        ErrorMessage = null;
        IsPermissionError = false;
        ShowAudioSettingsLink = false;
        ShowMicrophoneSettingsLink = false;
        _missingFolderErrorMessage = null;
        _switchOfferFromSilence = false;
        _switchOfferFromStartFailure = false;
        ShowSwitchToMicrophoneOffer = false;
        OnPropertyChanged(nameof(CanOfferSwitchInErrorBanner));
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
        _missingFolderErrorMessage = null;
        _switchOfferFromSilence = false;
        _switchOfferFromStartFailure = false;
        ShowSwitchToMicrophoneOffer = false;
        OnPropertyChanged(nameof(CanOfferSwitchInErrorBanner));
    }

    // Engine event handlers

    private void ApplyState(RecordingState state)
    {
        if (state is RecordingState.Completed or RecordingState.Faulted)
        {
            _pendingTerminalState = state;
            return;
        }

        _pendingTerminalState = null;
        ApplyStateCore(state);
    }

    private void ApplyStateCore(RecordingState state)
    {
        State = state;
        OnPropertyChanged(nameof(IsConsentReminderVisible));
        if (!IsActive)
            HasQuitConfirmation = false;
        if (state == RecordingState.Paused)
            ClearLiveOutageNotices();
        if (state is RecordingState.Completed or RecordingState.Faulted or RecordingState.Idle)
        {
            ClearLiveOutageNotices();
            if (_switchToMicrophoneAfterStop)
            {
                _switchToMicrophoneAfterStop = false;
                ApplySpeakerMode(SpeakerCaptureMode.Microphone);
                NoticeMessage = "Switched to microphone mode. Press Start to record speaker output and your voice with one microphone.";
            }

            Tracks.Clear();
            OnPropertyChanged(nameof(HasTracks));
            if (state == RecordingState.Idle)
                Elapsed = TimeSpan.Zero;

            // A low-disk stop is the only automatic stop whose message becomes a persistent dialog.
            if (state is RecordingState.Completed or RecordingState.Faulted
                && _lastDiskSpaceMessage is not null)
            {
                if (string.IsNullOrWhiteSpace(_persistentResilienceMessage))
                    SetPersistentResilience(_lastDiskSpaceMessage);
                else if (!_persistentResilienceMessage.Contains(_lastDiskSpaceMessage, StringComparison.Ordinal))
                    SetPersistentResilience(_persistentResilienceMessage + Environment.NewLine + _lastDiskSpaceMessage);
            }
            _lastDiskSpaceMessage = null;

            _silenceWarnings.Clear();
            if (_switchOfferFromSilence)
            {
                _switchOfferFromSilence = false;
                ShowSwitchToMicrophoneOffer = false;
            }
            _permissionDeniedSources.Clear();
            _microphoneDeliveredSound = false;
            _generalWarningMessage = null;
            _diskSpaceWarningMessage = null;
            _microphoneTooLoudWarningMessage = null;
            OnPropertyChanged(nameof(HasMicrophoneTooLoudWarning));
            WarningMessage = null;
            ZeroSignalMessage = null;
            OnDiskSpaceInputsChanged();
            if (IsAppsRefreshRelevant && !IsLoadingApps)
                _ = RefreshAppsAsync();
            if (IsBackendSupported)
            {
                _ = LoadMicrophonesAsync();
                _ = RefreshOutputDeviceAsync();
            }
        }
    }

    private void ApplyStatus(RecordingStatus status)
    {
        _lastTrackStatuses = status.Tracks.ToList();
        if (status.Tracks.Any(t => KindOfTrackKey(t.SourceKey) == RecordingSourceKind.Microphone && t.Level.Rms > 0.0005f))
            _microphoneDeliveredSound = true;
        if (_microphoneTooLoudWarningMessage is not null
            && status.Tracks.Any(t => KindOfTrackKey(t.SourceKey) == RecordingSourceKind.Microphone)
            && !status.Tracks.Any(t => KindOfTrackKey(t.SourceKey) == RecordingSourceKind.Microphone && t.IsMicrophoneTooLoud))
            ClearMicrophoneTooLoudWarning();
        if (State != status.State)
        {
            State = status.State;
            if (!IsActive)
                HasQuitConfirmation = false;
        }
        Elapsed = status.Elapsed;
        if (!OperatingSystem.IsLinux() && IsActive && status.State != RecordingState.Paused && (int)status.Elapsed.TotalSeconds != _trayElapsedSeconds)
        {
            _trayElapsedSeconds = (int)status.Elapsed.TotalSeconds;
            UpdateTrayIndicator();
        }

        for (int i = Tracks.Count - 1; i >= 0; i--)
        {
            if (!BelongsToCurrentSetup(Tracks[i].Key))
            {
                Tracks.RemoveAt(i);
                OnPropertyChanged(nameof(HasTracks));
            }
        }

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

        foreach (RecordingSourceKind kind in _silenceWarnings.Keys.ToList())
        {
            List<TrackStatus> ofKind = status.Tracks.Where(t => KindOfTrackKey(t.SourceKey) == kind).ToList();
            if (ofKind.Count > 0 && ofKind.All(t => !t.IsSilent))
                _silenceWarnings.Remove(kind);
        }

        UpdateWarningMessage();
        if (_switchOfferFromSilence && !_silenceWarnings.Keys.Any(k => k != RecordingSourceKind.Microphone))
        {
            _switchOfferFromSilence = false;
            ShowSwitchToMicrophoneOffer = false;
        }

        // The lid-closed hint only makes sense for the built-in microphone; external microphones can be silent on purpose.
        bool micZero = _lastTrackStatuses.Any(t => KindOfTrackKey(t.SourceKey) == RecordingSourceKind.Microphone
            && t.ZeroSignal && t.IsBuiltInMicrophone == true);
        ZeroSignalMessage = micZero
            ? "No microphone signal for 2 seconds: the microphone is sending only zeros. On a MacBook with the lid closed, the built-in microphone is disabled. Use an external microphone or open the lid."
            : null;
    }

    private void ApplyMessage(RecordingMessage message)
    {
        if (string.IsNullOrWhiteSpace(message.Text))
            return;
        string text = message.Text;
        if (message.IsRecovery)
        {
            if (message.SourceKind is RecordingSourceKind recoveryKind)
                _outageMessages.Remove(recoveryKind);
            else
                _outageMessages.Clear();
            RefreshResilienceMessage();
            _liveRecoveryNotice = text;
            NoticeMessage = text;
            return;
        }
        if (message.Kind == FaultKind.MicrophoneTooLoud)
        {
            if (_microphoneTooLoudShown)
                return;
            _microphoneTooLoudShown = true;
            _microphoneTooLoudWarned = true;
            _microphoneTooLoudWarningMessage = text;
            OnPropertyChanged(nameof(HasMicrophoneTooLoudWarning));
            UpdateWarningMessage();
            return;
        }
        if (message.Kind == FaultKind.NoSignal && message.SourceKind is RecordingSourceKind signalKind)
        {
            if (signalKind == RecordingSourceKind.Microphone && _microphoneDeliveredSound)
                return;
            ApplySilenceWarning(signalKind, text);
            return;
        }
        if (message.Kind == FaultKind.DiskSpaceStop)
            _lastDiskSpaceMessage = text;
        bool resilience = message.Kind is FaultKind.AppExited or FaultKind.DeviceChanged
            or FaultKind.BackendUnavailable or FaultKind.Other;
        if (resilience)
        {
            if (message.Kind == FaultKind.DeviceChanged && message.SourceKind is RecordingSourceKind outageKind)
            {
                _outageMessages[outageKind] = text;
                RefreshResilienceMessage();
            }
            else
            {
                SetPersistentResilience(text);
            }
        }
        bool persistentProblem = resilience;
        if (message.IsWarning && !persistentProblem)
        {
            if (message.Kind == FaultKind.PermissionDenied && message.SourceKind is RecordingSourceKind deniedKind)
            {
                _permissionDeniedSources.Add(deniedKind);
                _silenceWarnings.Remove(deniedKind);
            }
            if (IsSilenceWarning(text) && message.SourceKind is RecordingSourceKind kind)
            {
                ApplySilenceWarning(kind, text);
            }
            else if (message.Kind == FaultKind.DiskSpace)
            {
                _diskSpaceWarningMessage = text;
                UpdateWarningMessage();
            }
            else
            {
                _generalWarningMessage = text;
                UpdateWarningMessage();
                if (IsSystemAudioMode && IsSilenceWarning(text))
                    ShowSwitchToMicrophoneOffer = true;
            }
        }
        else if (!persistentProblem)
        {
            NoticeMessage = text;
        }
    }

    private void ApplySilenceWarning(RecordingSourceKind kind, string text)
    {
        if (_permissionDeniedSources.Contains(kind))
            return;
        _silenceWarnings[kind] = text;
        UpdateWarningMessage();
        bool loopbackSilent = kind != RecordingSourceKind.Microphone
            || !_lastTrackStatuses.Any(t => KindOfTrackKey(t.SourceKey) != RecordingSourceKind.Microphone && !t.IsSilent);
        if (loopbackSilent && IsSystemAudioMode && HasSystemOrAppSource)
        {
            _switchOfferFromSilence = true;
            ShowSwitchToMicrophoneOffer = true;
        }
    }

    private bool HasSystemOrAppSource =>
        _systemSourceChoice == SourceChoice.System
        || (_systemSourceChoice == SourceChoice.Application && _selectedApp is not null);

    private void UpdateWarningMessage()
    {
        var parts = new List<string>();
        if (_generalWarningMessage is not null)
            parts.Add(_generalWarningMessage);
        if (_diskSpaceWarningMessage is not null && !IsDiskWarningShownInRecordLine)
            parts.Add(_diskSpaceWarningMessage);
        foreach (string warning in _silenceWarnings.Values)
        {
            if (!parts.Contains(warning))
                parts.Add(warning);
        }
        if (_microphoneTooLoudWarningMessage is not null && !parts.Contains(_microphoneTooLoudWarningMessage))
            parts.Add(_microphoneTooLoudWarningMessage);
        WarningMessage = parts.Count == 0 ? null : string.Join(Environment.NewLine, parts);
    }

    private void ClearMicrophoneTooLoudWarning()
    {
        if (_microphoneTooLoudWarningMessage is null)
            return;
        _microphoneTooLoudWarningMessage = null;
        OnPropertyChanged(nameof(HasMicrophoneTooLoudWarning));
        UpdateWarningMessage();
    }

    private void DismissMicrophoneTooLoudWarning() => ClearMicrophoneTooLoudWarning();

    private static RecordingSourceKind KindOfTrackKey(string sourceKey) =>
        sourceKey == "microphone"
            ? RecordingSourceKind.Microphone
            : sourceKey.StartsWith("app-", StringComparison.Ordinal)
                ? RecordingSourceKind.Application
                : RecordingSourceKind.System;

    private void ApplyCompleted(RecordingResult result, bool engineStopReturned)
    {
        ApplyCompletedResult(result);
        if (_pendingTerminalState is { } terminal)
        {
            if (_stopAndQuitRequested)
            {
                if (!engineStopReturned)
                    return;
                _pendingTerminalState = null;
                _stopAndQuitRequested = false;
                _showWindowAfterStop = false;
                ApplyStateCore(terminal);
                if (!HasQuitBlockingMessage(result))
                {
                    _quitRaised = true;
                    RaiseQuit();
                    return;
                }
                ShowMainWindowRequested?.Invoke();
                return;
            }
            _pendingTerminalState = null;
            bool showWindow = _showWindowAfterStop || !_windowVisible;
            _showWindowAfterStop = false;
            if (showWindow)
                ShowMainWindowRequested?.Invoke();
            ApplyStateCore(terminal);
        }
    }

    private bool HasQuitBlockingMessage(RecordingResult result) =>
        !result.Succeeded
        || result.Error is not null
        || result.ConversionErrors.Count > 0
        || !string.IsNullOrWhiteSpace(result.Message)
        || !string.IsNullOrWhiteSpace(ErrorMessage)
        || !string.IsNullOrWhiteSpace(ResilienceMessage)
        || !string.IsNullOrWhiteSpace(NoticeMessage);

    private void ApplyCompletedResult(RecordingResult result)
    {
        if (_discarding)
            return;
        if (_discardSuppressedResult is not null && ReferenceEquals(result, _discardSuppressedResult))
        {
            _discardSuppressedResult = null;
            return;
        }
        if (ReferenceEquals(_lastResult, result))
            return;
        _lastResult = result;
        if (!string.IsNullOrWhiteSpace(result.Message))
        {
            string stopMessage = DedupeMessage(result.Message);
            if (IsResilienceNotice(stopMessage))
                SetPersistentResilience(stopMessage);
        }
        if (result.OutputPaths.Count > 0)
        {
            _library.RegisterAll(result.OutputPaths);
        }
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

            if (_microphoneTooLoudWarned && lines.Count > 0)
                lines.Add("The microphone was too loud in parts of this recording.");

            ResultMessage = string.Join(Environment.NewLine, lines);
        }

        bool failed = !result.Succeeded || result.Error is not null;
        if (failed)
        {
            string failureText = DedupeMessage(result.Error?.Message ?? result.Message ?? "The recording ended with an error.");
            _switchOfferFromStartFailure = false;
            OnPropertyChanged(nameof(CanOfferSwitchInErrorBanner));
            _missingFolderErrorMessage = null;
            const string missingFolderPrefix = "The save folder is missing: ";
            if (failureText.StartsWith(missingFolderPrefix, StringComparison.Ordinal))
            {
                string folder = failureText[missingFolderPrefix.Length..].Trim().TrimEnd('.');
                if (string.IsNullOrWhiteSpace(folder))
                    folder = SaveFolder;
                failureText = $"The recording stopped because the save folder is no longer available: {folder}. Connect the drive again to recover what was saved.";
                _missingFolderErrorMessage = failureText;
                ShowChangeSaveFolderAction = true;
            }
            if (result.Error is IOException or UnauthorizedAccessException
                && !failureText.Contains(SaveFolder, StringComparison.Ordinal))
            {
                failureText = $"{failureText.TrimEnd('.')}. Save folder: {SaveFolder}.";
            }
            bool duplicateOfResilience = ResilienceMessage is not null
                && (ResilienceMessage.Contains(failureText.TrimEnd('.'), StringComparison.OrdinalIgnoreCase)
                    || failureText.Contains(ResilienceMessage.TrimEnd('.'), StringComparison.OrdinalIgnoreCase));
            if (duplicateOfResilience && IsResilienceNotice(failureText))
            {
                ErrorMessage = null;
                IsPermissionError = false;
            }
            else
            {
                ErrorMessage = failureText;
                if (duplicateOfResilience)
                    SetPersistentResilience(null);
                IsPermissionError = failureText.Contains("permission", StringComparison.OrdinalIgnoreCase);
            }
            if (IsPermissionError)
            {
                bool mentionsMicrophone = failureText.Contains("microphone", StringComparison.OrdinalIgnoreCase);
                ShowMicrophoneSettingsLink = mentionsMicrophone;
                ShowAudioSettingsLink = !mentionsMicrophone;
            }
        }
    }

    // Helpers

    private bool BelongsToCurrentSetup(string key)
    {
        if (IsMicrophoneMode)
            return key == "microphone";
        if (key == "microphone")
            return MicrophoneEnabled;
        if (_systemSourceChoice == SourceChoice.System)
            return key == "system";
        if (_systemSourceChoice == SourceChoice.Application)
            return SelectedApp is not null && key != "system" && key != "microphone";
        return false;
    }

    private static bool IsResilienceNotice(string text) =>
        text.Contains("exited", StringComparison.OrdinalIgnoreCase)
        || text.Contains("device", StringComparison.OrdinalIgnoreCase)
        || text.Contains("stopped", StringComparison.OrdinalIgnoreCase)
        || text.Contains("disk", StringComparison.OrdinalIgnoreCase)
        || text.Contains("kept", StringComparison.OrdinalIgnoreCase);

    private static string DedupeMessage(string text)
    {
        string trimmed = text.Trim();
        if (trimmed.Length == 0)
            return trimmed;
        bool endedWithPeriod = trimmed.EndsWith('.');
        string[] sentences = trimmed.Split(". ", StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var kept = new List<string>();
        foreach (string sentence in sentences)
        {
            if (kept.Count == 0 || !string.Equals(kept[^1], sentence, StringComparison.OrdinalIgnoreCase))
                kept.Add(sentence);
        }
        string joined = string.Join(". ", kept);
        return endedWithPeriod && !joined.EndsWith('.') ? joined + "." : joined;
    }

    private static bool IsSilenceWarning(string text) =>
        text.Contains("No audio has been detected", StringComparison.OrdinalIgnoreCase);

    private void ClearTransientMessages()
    {
        _persistentResilienceMessage = null;
        ErrorMessage = null;
        IsPermissionError = false;
        ShowAudioSettingsLink = false;
        ShowMicrophoneSettingsLink = false;
        ClearLiveOutageNotices();
        NoticeMessage = null;
        ResultMessage = null;
        _generalWarningMessage = null;
        _diskSpaceWarningMessage = null;
        _microphoneTooLoudWarningMessage = null;
        _microphoneTooLoudShown = false;
        _microphoneTooLoudWarned = false;
        OnPropertyChanged(nameof(HasMicrophoneTooLoudWarning));
        _silenceWarnings.Clear();
        _permissionDeniedSources.Clear();
        _microphoneDeliveredSound = false;
        _missingFolderErrorMessage = null;
        _switchOfferFromSilence = false;
        _switchOfferFromStartFailure = false;
        OnPropertyChanged(nameof(CanOfferSwitchInErrorBanner));
        WarningMessage = null;
        ZeroSignalMessage = null;
        ShowSwitchToMicrophoneOffer = false;
        _lastResult = null;
        OnPropertyChanged(nameof(SwitchToMicrophoneLabel));
    }

    private void SaveSettings()
    {
        _settingsService.Save(_settings);
        OnPropertyChanged(nameof(OutputSummary));
        OnPropertyChanged(nameof(FormatSizeHint));
        OnPropertyChanged(nameof(SelectedOutputModeChoice));
        OnDiskSpaceInputsChanged();
    }

    private void RaiseTransportStateChanged()
    {
        OnPropertyChanged(nameof(StateText));
        OnPropertyChanged(nameof(WindowTitle));
        OnPropertyChanged(nameof(IsRecording));
        OnPropertyChanged(nameof(IsPaused));
        OnPropertyChanged(nameof(IsActive));
        OnPropertyChanged(nameof(IsDiscardAvailable));
        RequestDiscardCommand.NotifyCanExecuteChanged();
        if (!IsDiscardAvailable)
            IsDiscardConfirmationVisible = false;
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
        OnPropertyChanged(nameof(CanOfferSwitchInErrorBanner));
        OnPropertyChanged(nameof(ShowEchoWarning));
        RefreshAppsCommand.NotifyCanExecuteChanged();
        SwitchToMicrophoneCommand.NotifyCanExecuteChanged();
        RefreshOutputDeviceCommand.NotifyCanExecuteChanged();
    }

    // Recording indicator outside the window (R12)

    public bool CanHideWindowWhileRecording => _tray is { IsAvailable: true };

    public string? TrayUnavailableMessage
    {
        get => _trayUnavailableMessage;
        private set
        {
            if (SetProperty(ref _trayUnavailableMessage, value))
                OnPropertyChanged(nameof(HasTrayUnavailableMessage));
        }
    }

    public bool HasTrayUnavailableMessage => !string.IsNullOrWhiteSpace(_trayUnavailableMessage);

    public bool IsWindowVisible => _windowVisible;

    public void SetWindowVisible(bool visible)
    {
        if (visible)
        {
            StartDiskSpaceTimer();
            _ = RefreshDiskSpaceAsync();
        }
        else
        {
            StopDiskSpaceTimer();
        }
        if (_windowVisible == visible)
        {
            RaiseDiskSpaceDisplayChanged();
            return;
        }
        _windowVisible = visible;
        OnPropertyChanged(nameof(IsWindowVisible));
        RaiseDiskSpaceDisplayChanged();
        if (IsActive)
            UpdateTrayIndicator();
        if (!visible && IsActive && (!_trayShown || _tray is not { IsAvailable: true }))
            ShowMainWindowRequested?.Invoke();
    }

    public void NotifyTrayUnavailable()
    {
        TrayUnavailableMessage = "This desktop has no tray area, so the window stays open while recording. Stop the recording to close the app.";
        EnsureWindowReachable();
    }

    public void RaiseShowMainWindow() => ShowMainWindowRequested?.Invoke();

    public void RaiseQuit() => QuitRequested?.Invoke();

    private Task StopAndShowAsync()
    {
        if (!IsActive)
        {
            RaiseShowMainWindow();
            return Task.CompletedTask;
        }
        _showWindowAfterStop = true;
        return StopAsync();
    }

    private Task StopAndQuitAsync()
    {
        if (_stopAndQuitRequested || _quitRaised)
            return Task.CompletedTask;
        if (!IsActive)
        {
            if (HasQuitBlockingMessageForIdle())
                RaiseShowMainWindow();
            else
            {
                _quitRaised = true;
                RaiseQuit();
            }
            return Task.CompletedTask;
        }
        _stopAndQuitRequested = true;
        return StopAsync();
    }

    private bool HasQuitBlockingMessageForIdle() =>
        !string.IsNullOrWhiteSpace(ErrorMessage)
        || ResilienceMessage is not null
        || !string.IsNullOrWhiteSpace(WarningMessage)
        || !string.IsNullOrWhiteSpace(NoticeMessage)
        || !string.IsNullOrWhiteSpace(TrayUnavailableMessage);

    private void EnsureWindowReachable()
    {
        if (!_windowVisible)
            ShowMainWindowRequested?.Invoke();
    }

    public bool HasQuitConfirmation
    {
        get => _hasQuitConfirmation;
        private set
        {
            if (SetProperty(ref _hasQuitConfirmation, value))
                ConfirmQuitCommand.NotifyCanExecuteChanged();
        }
    }

    public Task RequestQuitAsync()
    {
        if (!IsActive)
        {
            HasQuitConfirmation = false;
            QuitRequested?.Invoke();
            return Task.CompletedTask;
        }

        // Quitting mid-recording asks first: "Stop and save" stops exactly like the Stop button
        // (files saved and converted), "Cancel" keeps the recording running.
        HasQuitConfirmation = true;
        ShowMainWindowRequested?.Invoke();
        return Task.CompletedTask;
    }

    private async Task ConfirmQuitAsync()
    {
        if (!HasQuitConfirmation)
            return;
        HasQuitConfirmation = false;
        if (IsActive)
            await StopAsync();
        if (IsActive)
            return;
        QuitRequested?.Invoke();
    }

    private void CancelQuit() => HasQuitConfirmation = false;

    private void UpdateTrayIndicator()
    {
        if (!IsActive)
        {
            TrayUnavailableMessage = null;
            _trayElapsedSeconds = 0;
            if (_trayShown && _tray is not null)
            {
                _tray.Hide();
                _trayShown = false;
            }
            return;
        }

        if (_tray is null)
            return;

        string statusText = State switch
        {
            RecordingState.Paused => $"Paused - {AppConstants.Name}",
            RecordingState.Converting => $"Converting - {AppConstants.Name}",
            _ => OperatingSystem.IsLinux()
                ? $"Recording - {AppConstants.Name}"
                : $"Recording {ElapsedText} - {AppConstants.Name}",
        };

        try
        {
            if (!_tray.IsAvailable)
            {
                TrayUnavailableMessage = "This desktop has no tray area, so the recording indicator stays in the app window and the window stays open while recording.";
                EnsureWindowReachable();
                return;
            }

            var actions = new TrayMenuActions(
                ShowWindow: () => _dispatcher.Post(RaiseShowMainWindow),
                StopRecording: () => _dispatcher.Post(() => _ = StopAsync()),
                Quit: () => _dispatcher.Post(() => _ = RequestQuitAsync()),
                StopAndShowWindow: () => _dispatcher.Post(() => _ = StopAndShowAsync()),
                StopAndQuit: () => _dispatcher.Post(() => _ = StopAndQuitAsync()));
            if (!_trayShown)
            {
                _tray.ShowRecording(statusText, actions, _windowVisible);
                _trayShown = true;
            }
            else
            {
                _tray.UpdateRecording(statusText, _windowVisible);
            }

            TrayUnavailableMessage = null;
        }
        catch (Exception)
        {
            _trayShown = false;
            TrayUnavailableMessage = "The tray indicator could not be shown on this desktop. The recording indicator stays in the app window and the window stays open while recording.";
            EnsureWindowReachable();
        }
    }

    public async ValueTask DisposeAsync()
    {
        StopDiskSpaceTimer();
        if (_trayShown && _tray is not null)
        {
            _tray.Hide();
            _trayShown = false;
        }
        await Converter.DisposeAsync();
        if (_ownsEngine)
            await _engine.DisposeAsync();
    }
}
