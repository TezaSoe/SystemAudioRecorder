using CommunityToolkit.Mvvm.ComponentModel;
using SystemAudioRecording.Core.Models;

namespace SystemAudioRecording.App.ViewModels;

public sealed record Choice<T>(T Value, string Label)
{
    public override string ToString() => Label;
}

public sealed partial class FormatChoice : ObservableObject
{
    public FormatChoice(RecordingFormat value, string label)
    {
        Value = value;
        Label = label;
    }

    public RecordingFormat Value { get; }

    [ObservableProperty]
    private string _label;

    public override string ToString() => Label;
}
