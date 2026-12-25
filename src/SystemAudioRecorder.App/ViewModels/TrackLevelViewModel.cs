using TezaSoe.SystemAudioRecording.Core.Recording;
using CommunityToolkit.Mvvm.ComponentModel;

namespace SystemAudioRecorder.App.ViewModels;

public sealed class TrackLevelViewModel : ObservableObject
{
    private double _level;
    private bool _isSilent = true;
    private bool _zeroSignal;
    private bool _hasFault;
    private string? _faultText;
    private bool _isMicrophone;

    public TrackLevelViewModel(string key, string displayName)
    {
        Key = key;
        DisplayName = displayName;
        _isMicrophone = key == "microphone";
    }

    public string Key { get; }

    public string DisplayName { get; private set; }

    public bool IsMicrophone
    {
        get => _isMicrophone;
        private set => SetProperty(ref _isMicrophone, value);
    }

    public double Level
    {
        get => _level;
        private set => SetProperty(ref _level, value);
    }

    public bool IsSilent
    {
        get => _isSilent;
        private set => SetProperty(ref _isSilent, value);
    }

    public bool ZeroSignal
    {
        get => _zeroSignal;
        private set => SetProperty(ref _zeroSignal, value);
    }

    public bool HasFault
    {
        get => _hasFault;
        private set => SetProperty(ref _hasFault, value);
    }

    public string? FaultText
    {
        get => _faultText;
        private set => SetProperty(ref _faultText, value);
    }

    public void Update(TrackStatus status)
    {
        IsMicrophone = status.SourceKey == "microphone";
        DisplayName = IsMicrophone && !string.IsNullOrWhiteSpace(status.CurrentDeviceName)
            ? status.CurrentDeviceName!
            : status.DisplayName;
        Level = ToMeter(Math.Max(status.Level.Peak, status.Level.Rms));
        IsSilent = status.IsSilent;
        ZeroSignal = status.ZeroSignal;
        HasFault = status.Fault is not null;
        FaultText = status.Fault;
        OnPropertyChanged(nameof(DisplayName));
    }

    public static double ToMeter(float rms)
    {
        if (rms <= 0f)
            return 0;
        double decibels = 20 * Math.Log10(rms);
        return Math.Clamp((decibels + 60) / 60, 0, 1);
    }
}
