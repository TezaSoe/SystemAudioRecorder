using System.Text.Json;
using System.Text.Json.Serialization;
using TezaSoe.SystemAudioRecording.Core.Models;

namespace TezaSoe.SystemAudioRecording.Core.Recovery;

public sealed class TrackManifest
{
    public string SourceKey { get; set; } = "";
    public RecordingSourceKind Kind { get; set; }
    public string DisplayName { get; set; } = "";
    public string TempFileName { get; set; } = "";
    /// <summary>Final WAV path planned for this track before files are renamed.</summary>
    public string? FinalPath { get; set; }
}

public sealed class RecordingManifest
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public DateTimeOffset StartedAt { get; set; }
    public string SaveFolder { get; set; } = "";
    public string BaseName { get; set; } = "";
    public OutputMode OutputMode { get; set; }
    public RecordingFormat Format { get; set; }
    public int BitrateKbps { get; set; }
    public List<TrackManifest> Tracks { get; set; } = [];
    public bool WasPaused { get; set; }
    /// <summary>Final mixed WAV path planned before mixing.</summary>
    public string? MixedFinalPath { get; set; }
}

public sealed record PendingPaths(string Folder, string FilePath);

public sealed class PendingRecordingStore
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() },
    };

    public PendingRecordingStore(string saveFolder)
    {
        Folder = Path.Combine(saveFolder, ".system-audio-recording", "pending");
    }

    public string Folder { get; }

    public string Save(RecordingManifest manifest)
    {
        Directory.CreateDirectory(Folder);
        string path = Path.Combine(Folder, manifest.Id + ".json");
        string temp = path + ".tmp";
        using (var stream = new FileStream(temp, FileMode.Create, FileAccess.Write, FileShare.None))
        {
            JsonSerializer.Serialize(stream, manifest, JsonOptions);
            stream.Flush(flushToDisk: true);
        }
        File.Move(temp, path, overwrite: true);
        return path;
    }

    public IReadOnlyList<(string Path, RecordingManifest Manifest)> LoadAll()
    {
        var result = new List<(string, RecordingManifest)>();
        if (!Directory.Exists(Folder))
            return result;
        foreach (string path in Directory.EnumerateFiles(Folder, "*.json"))
        {
            try
            {
                RecordingManifest? manifest = JsonSerializer.Deserialize<RecordingManifest>(File.ReadAllText(path), JsonOptions);
                if (manifest is not null && !string.IsNullOrWhiteSpace(manifest.SaveFolder))
                    result.Add((path, manifest));
            }
            catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
            {
                // A malformed manifest is left in place for inspection; it is not deleted.
            }
        }

        return result;
    }

    public void Delete(string manifestPath)
    {
        if (File.Exists(manifestPath))
            File.Delete(manifestPath);
    }

    /// <summary>Marks pending manifests as dismissed for good without deleting the manifest or any audio.</summary>
    public IReadOnlyList<string> DismissAll(string? excludeManifestId = null)
    {
        var dismissed = new List<string>();
        if (!Directory.Exists(Folder))
            return dismissed;
        foreach (string path in Directory.EnumerateFiles(Folder, "*.json"))
        {
            try
            {
                if (excludeManifestId is not null)
                {
                    RecordingManifest? manifest = JsonSerializer.Deserialize<RecordingManifest>(File.ReadAllText(path), JsonOptions);
                    if (manifest?.Id == excludeManifestId)
                        continue;
                }
                string dismissedPath = path + ".dismissed";
                File.Move(path, dismissedPath, overwrite: true);
                dismissed.Add(path);
            }
            catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
            {
            }
        }
        return dismissed;
    }
}
