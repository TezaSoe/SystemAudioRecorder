using CommunityToolkit.Mvvm.ComponentModel;
using SystemAudioRecording.Core.Models;

namespace SystemAudioRecording.App.ViewModels;

public sealed partial class MicrophoneChoice : ObservableObject
{
    public MicrophoneChoice(AudioDeviceInfo info)
    {
        Id = info.Id;
        _name = info.Name;
        _isDefault = info.IsDefault;
    }

    public string Id { get; }

    [ObservableProperty]
    private string _name;

    [ObservableProperty]
    private bool _isDefault;

    public void Update(AudioDeviceInfo info)
    {
        Name = info.Name;
        IsDefault = info.IsDefault;
    }

    public override string ToString() => Name;
}
