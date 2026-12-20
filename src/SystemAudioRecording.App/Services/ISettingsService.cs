using SystemAudioRecording.Core.Models;
using SystemAudioRecording.Core.Settings;

namespace SystemAudioRecording.App.Services;

public interface ISettingsService
{
    AppSettings Load();
    void Save(AppSettings settings);
}

public sealed class JsonSettingsService : ISettingsService
{
    private readonly SettingsStore _store;

    public JsonSettingsService(SettingsStore? store = null) => _store = store ?? new SettingsStore();

    public string SettingsPath => _store.SettingsPath;

    public AppSettings Load() => _store.Load().Normalize();

    public void Save(AppSettings settings) => _store.Save(settings.Normalize());
}
