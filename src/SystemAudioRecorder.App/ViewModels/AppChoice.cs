using CommunityToolkit.Mvvm.ComponentModel;
using TezaSoe.SystemAudioRecording.Core.Models;

namespace SystemAudioRecorder.App.ViewModels;

public sealed partial class AppChoice : ObservableObject
{
    public AppChoice(AudioAppInfo info)
    {
        Id = info.Id;
        _name = info.Name;
        _detail = info.Detail;
        _isPlaying = info.IsPlaying;
    }

    public string Id { get; }

    [ObservableProperty]
    private string _name;

    [ObservableProperty]
    private string? _detail;

    [ObservableProperty]
    private bool _isPlaying;

    public void Update(AudioAppInfo info)
    {
        Name = info.Name;
        Detail = info.Detail;
        IsPlaying = info.IsPlaying;
    }

    public void MarkNotPlaying()
    {
        IsPlaying = false;
        Detail = "Not playing audio right now";
    }

    public override string ToString() => Name;
}
