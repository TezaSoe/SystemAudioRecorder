using System.IO;
using CommunityToolkit.Mvvm.ComponentModel;
using SystemAudioRecording.App.Services;

namespace SystemAudioRecording.App.ViewModels;

public sealed class RecordingItemViewModel : ObservableObject
{
    private bool _isSelected;
    private string _path;
    private string _fileName;
    private readonly Action<RecordingItemViewModel>? _selectionChanged;

    public RecordingItemViewModel(RecordingFileInfo info, Action<RecordingItemViewModel>? selectionChanged = null)
    {
        _selectionChanged = selectionChanged;
        _path = info.Path;
        _fileName = info.FileName;
        Format = info.Format;
        SizeBytes = info.SizeBytes;
        CreatedAt = info.CreatedAt;
        Duration = info.Duration;
    }

    public string Path => _path;

    public string FileName => _fileName;

    public string Format { get; }

    public long SizeBytes { get; }

    public DateTimeOffset CreatedAt { get; }

    public TimeSpan? Duration { get; }

    public string DateText => CreatedAt.ToLocalTime().ToString("yyyy-MM-dd HH:mm");

    public string SizeText => FormatBytes(SizeBytes);

    public string DurationText => Duration is { } d ? FormatDuration(d) : "—";

    public bool IsSelected
    {
        get => _isSelected;
        set
        {
            if (SetProperty(ref _isSelected, value))
                _selectionChanged?.Invoke(this);
        }
    }

    public void ApplyRenamed(string newPath)
    {
        _path = newPath;
        _fileName = System.IO.Path.GetFileName(newPath);
        OnPropertyChanged(nameof(Path));
        OnPropertyChanged(nameof(FileName));
    }

    public static string FormatDuration(TimeSpan duration)
    {
        if (duration < TimeSpan.Zero)
            duration = TimeSpan.Zero;
        return duration.TotalHours >= 1
            ? $"{(int)duration.TotalHours}:{duration.Minutes:00}:{duration.Seconds:00}"
            : $"{duration.Minutes:00}:{duration.Seconds:00}";
    }

    public static string FormatBytes(long bytes)
    {
        if (bytes < 1024)
            return $"{bytes} B";
        if (bytes < 1024 * 1024)
            return $"{bytes / 1024d:0.#} KB";
        if (bytes < 1024L * 1024 * 1024)
            return $"{bytes / (1024d * 1024):0.#} MB";
        return $"{bytes / (1024d * 1024 * 1024):0.##} GB";
    }
}
