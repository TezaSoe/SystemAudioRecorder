using TezaSoe.SystemAudioRecording.Core.Audio;
using TezaSoe.SystemAudioRecording.Core.Models;

namespace TezaSoe.SystemAudioRecording.Core.Recovery;

public sealed record TrackFinalization(string SourceKey, RecordingSourceKind Kind, string DisplayName, string WavPath);

public sealed record FinalizationOutcome(
    string BaseName,
    IReadOnlyList<string> WavOutputPaths,
    IReadOnlyList<string> FinalOutputPaths,
    IReadOnlyList<TrackFinalization> Tracks,
    IReadOnlyList<string> ConversionErrors,
    bool NeedsConversion,
    string? Message);

public sealed record RecoveredRecording(string ManifestId, string BaseName, RecordingFormat OriginalFormat, int BitrateKbps, FinalizationOutcome Outcome, DateTimeOffset StartedAt);

public sealed record RecoverySummary(IReadOnlyList<RecoveredRecording> Recovered, IReadOnlyList<string> Errors);
