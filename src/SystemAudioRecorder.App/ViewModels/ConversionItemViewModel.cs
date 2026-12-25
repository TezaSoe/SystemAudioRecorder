using System.IO;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using TezaSoe.SystemAudioRecording.Core.Conversion;

namespace SystemAudioRecorder.App.ViewModels;

public enum ConversionItemState
{
    Pending,
    Converting,
    Succeeded,
    Failed,
    Cancelled,
}

public sealed class ConversionItemViewModel : ObservableObject
{
    private ConversionItemState _state = ConversionItemState.Pending;
    private double _progressPercent;
    private string? _outputPath;
    private string? _error;
    private CancellationTokenSource? _cts;

    public ConversionItemViewModel(string sourcePath)
    {
        SourcePath = sourcePath;
        FileName = Path.GetFileName(sourcePath);
        CancelCommand = new RelayCommand(RequestCancel, () => CanCancel);
    }

    public string SourcePath { get; }

    public string FileName { get; }

    public IRelayCommand CancelCommand { get; }

    public ConversionItemState State
    {
        get => _state;
        private set
        {
            if (SetProperty(ref _state, value))
            {
                OnPropertyChanged(nameof(CanCancel));
                OnPropertyChanged(nameof(StatusText));
                CancelCommand.NotifyCanExecuteChanged();
            }
        }
    }

    public double ProgressPercent
    {
        get => _progressPercent;
        private set
        {
            if (SetProperty(ref _progressPercent, value))
                OnPropertyChanged(nameof(StatusText));
        }
    }

    public string? OutputPath
    {
        get => _outputPath;
        private set
        {
            if (SetProperty(ref _outputPath, value))
                OnPropertyChanged(nameof(StatusText));
        }
    }

    public string? Error
    {
        get => _error;
        private set
        {
            if (SetProperty(ref _error, value))
                OnPropertyChanged(nameof(StatusText));
        }
    }

    public bool CanCancel => State is ConversionItemState.Pending or ConversionItemState.Converting;

    public bool CancelRequested { get; private set; }

    public string StatusText => State switch
    {
        ConversionItemState.Pending => "Waiting",
        ConversionItemState.Converting => $"{ProgressPercent:0}%",
        ConversionItemState.Succeeded => string.IsNullOrWhiteSpace(OutputPath)
            ? "Done"
            : $"Done: {Path.GetFileName(OutputPath)}",
        ConversionItemState.Failed => string.IsNullOrWhiteSpace(Error) ? "Failed" : $"Failed: {Error}",
        ConversionItemState.Cancelled => "Cancelled",
        _ => string.Empty,
    };

    public void BeginConversion(CancellationTokenSource cancellation)
    {
        _cts = cancellation;
        ProgressPercent = 0;
        OutputPath = null;
        Error = null;
        State = ConversionItemState.Converting;
    }

    public void SetProgress(double fraction)
    {
        ProgressPercent = Math.Clamp(fraction, 0, 1) * 100;
    }

    public void Complete(ConversionResult result)
    {
        _cts = null;
        if (result.Cancelled || CancelRequested && !result.Succeeded)
        {
            State = ConversionItemState.Cancelled;
            Error = null;
            OutputPath = null;
            return;
        }

        if (result.Succeeded)
        {
            ProgressPercent = 100;
            OutputPath = result.OutputPath;
            Error = null;
            State = ConversionItemState.Succeeded;
            return;
        }

        OutputPath = null;
        Error = result.Error ?? "Conversion failed.";
        State = ConversionItemState.Failed;
    }

    public void RequestCancel()
    {
        if (!CanCancel)
            return;
        CancelRequested = true;
        if (State == ConversionItemState.Pending)
        {
            State = ConversionItemState.Cancelled;
            Error = null;
            OutputPath = null;
            return;
        }

        try
        {
            _cts?.Cancel();
        }
        catch (ObjectDisposedException)
        {
        }
    }
}
