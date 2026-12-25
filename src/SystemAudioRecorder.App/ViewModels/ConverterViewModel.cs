using System.Collections.ObjectModel;
using System.IO;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using SystemAudioRecorder.App.Services;
using TezaSoe.SystemAudioRecording.Core.Conversion;
using TezaSoe.SystemAudioRecording.Core.Models;

namespace SystemAudioRecorder.App.ViewModels;

public sealed class ConverterViewModel : ObservableObject
{
    private static readonly IReadOnlyList<int> Mp3Bitrates = [128, 160, 192, 256, 320];
    private static readonly IReadOnlyList<int> OpusBitrates = [48, 64, 96, 128, 160, 192];
    private static readonly string[] SupportedInputExtensions = [".wav", ".mp3", ".opus", ".ogg"];

    private readonly IAudioConversionService _conversionService;
    private readonly ConversionQueueService _queue;
    private readonly IAppShell _shell;
    private readonly IUiDispatcher _dispatcher;
    private RecordingFormat _targetFormat = RecordingFormat.Mp3;
    private RecordingFormat? _bitrateChoicesFormat;
    private int _bitrateKbps = 192;
    private string _outputFolder;
    private bool _isConverting;
    private string? _summaryMessage;
    private bool _deleteOriginalAfterSuccess;

    public ConverterViewModel(
        IAudioConversionService conversionService,
        IAppShell shell,
        IUiDispatcher dispatcher,
        string defaultOutputFolder)
    {
        _conversionService = conversionService;
        _queue = new ConversionQueueService(conversionService);
        _shell = shell;
        _dispatcher = dispatcher;
        _outputFolder = defaultOutputFolder;

        TargetFormatChoices =
        [
            new Choice<RecordingFormat>(RecordingFormat.Wav, "WAV"),
            new Choice<RecordingFormat>(RecordingFormat.Mp3, "MP3"),
            new Choice<RecordingFormat>(RecordingFormat.Opus, "Opus"),
        ];
        AddFilesCommand = new AsyncRelayCommand(AddFilesFromPickerAsync);
        ChooseOutputFolderCommand = new AsyncRelayCommand(ChooseOutputFolderAsync);
        StartCommand = new AsyncRelayCommand(StartAsync, () => CanStart);
        ClearCompletedCommand = new RelayCommand(ClearCompleted, () => Items.Any(i => i.State is ConversionItemState.Succeeded or ConversionItemState.Failed or ConversionItemState.Cancelled));

        UpdateBitrateChoices();
    }

    public event Action<string>? OutputCreated;

    public event Action<string>? SourceDeleted;

    public ObservableCollection<ConversionItemViewModel> Items { get; } = [];

    public IReadOnlyList<Choice<RecordingFormat>> TargetFormatChoices { get; }

    public ObservableCollection<Choice<int>> BitrateChoices { get; } = [];

    public IAsyncRelayCommand AddFilesCommand { get; }

    public IAsyncRelayCommand ChooseOutputFolderCommand { get; }

    public IAsyncRelayCommand StartCommand { get; }

    public IRelayCommand ClearCompletedCommand { get; }

    public Choice<RecordingFormat>? SelectedTargetFormat
    {
        get => TargetFormatChoices.FirstOrDefault(c => c.Value == _targetFormat);
        set
        {
            if (value is null || value.Value == _targetFormat)
                return;
            _targetFormat = value.Value;
            UpdateBitrateChoices();
            OnPropertyChanged();
            OnPropertyChanged(nameof(IsBitrateEnabled));
            OnPropertyChanged(nameof(OutputFolderSummary));
            OnPropertyChanged(nameof(QualityNote));
            OnPropertyChanged(nameof(HasQualityNote));
        }
    }

    public bool IsBitrateEnabled => _targetFormat != RecordingFormat.Wav;

    public Choice<int>? SelectedBitrate
    {
        get => BitrateChoices.FirstOrDefault(c => c.Value == _bitrateKbps) ?? BitrateChoices.FirstOrDefault();
        set
        {
            if (value is null || value.Value == _bitrateKbps)
                return;
            _bitrateKbps = value.Value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(OutputFolderSummary));
        }
    }

    public string OutputFolder
    {
        get => _outputFolder;
        set
        {
            if (SetProperty(ref _outputFolder, value ?? string.Empty))
                OnPropertyChanged(nameof(OutputFolderSummary));
        }
    }

    public string OutputFolderSummary => _targetFormat switch
    {
        RecordingFormat.Mp3 => $"MP3, {_bitrateKbps} kbps",
        RecordingFormat.Opus => $"Opus, {_bitrateKbps} kbps",
        _ => "WAV 48 kHz, 16-bit",
    };

    public bool DeleteOriginalAfterSuccess
    {
        get => _deleteOriginalAfterSuccess;
        set => SetProperty(ref _deleteOriginalAfterSuccess, value);
    }

    public bool IsConverting
    {
        get => _isConverting;
        private set
        {
            if (SetProperty(ref _isConverting, value))
            {
                OnPropertyChanged(nameof(CanStart));
                OnPropertyChanged(nameof(IsNotConverting));
                StartCommand.NotifyCanExecuteChanged();
                AddFilesCommand.NotifyCanExecuteChanged();
            }
        }
    }

    public bool IsNotConverting => !_isConverting;

    public bool CanStart => !IsConverting && Items.Any(i => i.State == ConversionItemState.Pending);

    public bool HasItems => Items.Count > 0;

    public bool HasNoItems => Items.Count == 0;

    public string? SummaryMessage
    {
        get => _summaryMessage;
        private set
        {
            if (SetProperty(ref _summaryMessage, value))
                OnPropertyChanged(nameof(HasSummaryMessage));
        }
    }

    public bool HasSummaryMessage => !string.IsNullOrWhiteSpace(_summaryMessage);

    public string? QualityNote
    {
        get
        {
            bool hasPendingCompressed = Items.Any(i => i.State == ConversionItemState.Pending
                && AudioCodecFactory.DetectFormat(i.SourcePath) is RecordingFormat.Mp3 or RecordingFormat.Opus);
            if (!hasPendingCompressed)
                return null;
            return _targetFormat == RecordingFormat.Wav
                ? "Converting MP3 or Opus to WAV does not restore lost quality. The file only gets larger."
                : "Converting a compressed file again lowers the quality a little.";
        }
    }

    public bool HasQualityNote => QualityNote is not null;

    public void SetDefaultOutputFolder(string folder)
    {
        if (!string.IsNullOrWhiteSpace(folder))
            OutputFolder = folder;
    }

    public bool AddFiles(IEnumerable<string> paths)
    {
        bool added = false;
        foreach (string raw in paths)
        {
            if (string.IsNullOrWhiteSpace(raw))
                continue;
            string path = Path.GetFullPath(raw);
            if (!File.Exists(path))
                continue;
            if (!SupportedInputExtensions.Contains(Path.GetExtension(path), StringComparer.OrdinalIgnoreCase))
                continue;
            if (Items.Any(i => string.Equals(i.SourcePath, path, StringComparison.OrdinalIgnoreCase)))
                continue;

            var item = new ConversionItemViewModel(path);
            item.PropertyChanged += (_, args) =>
            {
                if (args.PropertyName == nameof(ConversionItemViewModel.State))
                    NotifyItemsChanged();
            };
            Items.Add(item);
            added = true;
        }

        if (added)
        {
            SummaryMessage = null;
            NotifyItemsChanged();
        }
        return added;
    }

    public Task StartAsync() => RunConversionsAsync();

    private async Task AddFilesFromPickerAsync()
    {
        if (IsConverting)
            return;
        IReadOnlyList<string> picked = await _shell.PickFilesAsync(OutputFolder).ConfigureAwait(true);
        AddFiles(picked);
    }

    private async Task ChooseOutputFolderAsync()
    {
        string? picked = await _shell.PickFolderAsync(OutputFolder).ConfigureAwait(true);
        if (!string.IsNullOrWhiteSpace(picked))
            OutputFolder = picked;
    }

    private async Task RunConversionsAsync()
    {
        if (IsConverting)
            return;

        SummaryMessage = null;
        if (!Directory.Exists(OutputFolder))
        {
            SummaryMessage = "Choose an existing output folder before converting.";
            return;
        }

        var pending = Items.Where(i => i.State == ConversionItemState.Pending).ToList();
        if (pending.Count == 0)
            return;

        IsConverting = true;
        int succeeded = 0;
        int failed = 0;
        int cancelled = 0;
        try
        {
            foreach (ConversionItemViewModel item in pending)
            {
                if (item.CancelRequested || item.State == ConversionItemState.Cancelled)
                {
                    cancelled++;
                    continue;
                }

                using var cts = new CancellationTokenSource();
                _dispatcher.Post(() => item.BeginConversion(cts));
                var request = new ConversionRequest(
                    item.SourcePath,
                    OutputFolder,
                    _targetFormat,
                    EffectiveBitrate(),
                    DeleteOriginalAfterSuccess);
                IProgress<double> progress = new DirectProgress(value => _dispatcher.Post(() => item.SetProgress(value)));

                ConversionResult result;
                try
                {
                    result = await _queue.EnqueueAsync(request, progress, cts.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    result = new ConversionResult(item.SourcePath, null, false, true, "Conversion cancelled.");
                }
                catch (Exception ex)
                {
                    result = new ConversionResult(item.SourcePath, null, false, false, ex.Message);
                }

                _dispatcher.Post(() => item.Complete(result));
                if (result.Succeeded)
                {
                    succeeded++;
                    if (!string.IsNullOrEmpty(result.OutputPath))
                        OutputCreated?.Invoke(result.OutputPath);
                    if (DeleteOriginalAfterSuccess && !File.Exists(item.SourcePath))
                        SourceDeleted?.Invoke(item.SourcePath);
                }
                else if (result.Cancelled)
                    cancelled++;
                else
                    failed++;
            }
        }
        finally
        {
            _dispatcher.Post(() =>
            {
                IsConverting = false;
                List<string> parts = [$"{succeeded} converted"];
                if (failed > 0)
                    parts.Add($"{failed} failed");
                if (cancelled > 0)
                    parts.Add($"{cancelled} cancelled");
                SummaryMessage = string.Join(", ", parts) + ".";
                NotifyItemsChanged();
            });
        }
    }

    private int EffectiveBitrate() => _targetFormat switch
    {
        RecordingFormat.Mp3 => _bitrateKbps,
        RecordingFormat.Opus => _bitrateKbps,
        _ => 192,
    };

    private void ClearCompleted()
    {
        if (IsConverting)
            return;
        foreach (ConversionItemViewModel item in Items.Where(i => i.State is ConversionItemState.Succeeded or ConversionItemState.Failed or ConversionItemState.Cancelled).ToList())
            Items.Remove(item);
        SummaryMessage = null;
        NotifyItemsChanged();
    }

    private void NotifyItemsChanged()
    {
        OnPropertyChanged(nameof(HasItems));
        OnPropertyChanged(nameof(HasNoItems));
        OnPropertyChanged(nameof(CanStart));
        OnPropertyChanged(nameof(QualityNote));
        OnPropertyChanged(nameof(HasQualityNote));
        StartCommand.NotifyCanExecuteChanged();
        ClearCompletedCommand.NotifyCanExecuteChanged();
    }

    private void UpdateBitrateChoices()
    {
        if (_targetFormat is not (RecordingFormat.Mp3 or RecordingFormat.Opus))
            return;
        if (_bitrateChoicesFormat != _targetFormat)
        {
            IReadOnlyList<int> values = _targetFormat == RecordingFormat.Opus ? OpusBitrates : Mp3Bitrates;
            if (!values.Contains(_bitrateKbps))
                _bitrateKbps = values[values.Count / 2];
            BitrateChoices.Clear();
            foreach (int v in values)
                BitrateChoices.Add(new Choice<int>(v, $"{v} kbps"));
            _bitrateChoicesFormat = _targetFormat;
        }
        OnPropertyChanged(nameof(SelectedBitrate));
    }

    private sealed class DirectProgress(Action<double> report) : IProgress<double>
    {
        public void Report(double value) => report(value);
    }

    public async ValueTask DisposeAsync()
    {
        await _queue.DisposeAsync().ConfigureAwait(false);
    }
}
