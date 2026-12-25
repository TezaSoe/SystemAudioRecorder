using TezaSoe.SystemAudioRecording.Core.Audio;
using TezaSoe.SystemAudioRecording.Core.Conversion;
using TezaSoe.SystemAudioRecording.Core.Models;
using TezaSoe.SystemAudioRecording.Core.Recording;
using TezaSoe.SystemAudioRecording.Core.Settings;
using Xunit;

namespace TezaSoe.SystemAudioRecording.Core.Tests;

public class ZeroSignalTests
{
    private static RecordingRequest MicRequest(string folder) =>
        new(folder, OutputMode.Mixed, RecordingFormat.Wav, AppConstants.DefaultMp3BitrateKbps, AppConstants.DefaultOpusBitrateKbps,
            [new RecordingSourceRequest(RecordingSourceKind.Microphone)]);

    [Fact]
    public async Task MicrophoneSendingOnlyZeros_RaisesZeroSignalFlag()
    {
        using var folder = new TempFolder();
        var backend = new FakeAudioCaptureBackend(new FakeBackendOptions(Silent: true));
        var engine = new RecordingEngine(backend, new AudioConversionService(), silenceSeconds: 10, zeroSignalSeconds: 0.2);
        bool sawZeroSignal = false;
        engine.StatusUpdated += status =>
        {
            if (status.Tracks.Any(t => t.SourceKey == "microphone" && t.ZeroSignal))
                sawZeroSignal = true;
        };
        try
        {
            await engine.StartAsync(MicRequest(folder.Path));
            long deadline = Environment.TickCount64 + 5_000;
            while (!sawZeroSignal && Environment.TickCount64 < deadline)
                await Task.Delay(20);
            Assert.True(sawZeroSignal, "A microphone stream of exact zeros should raise ZeroSignal after the configured time.");
            await engine.StopAsync();
        }
        finally
        {
            await engine.DisposeAsync();
        }
    }

    [Fact]
    public async Task MicrophoneWithTone_DoesNotRaiseZeroSignalFlag()
    {
        using var folder = new TempFolder();
        var backend = new FakeAudioCaptureBackend(new FakeBackendOptions(SystemToneHz: 440, MicrophoneToneHz: 220));
        var engine = new RecordingEngine(backend, new AudioConversionService(), silenceSeconds: 10, zeroSignalSeconds: 0.2);
        bool sawZeroSignal = false;
        engine.StatusUpdated += status =>
        {
            if (status.Tracks.Any(t => t.ZeroSignal))
                sawZeroSignal = true;
        };
        try
        {
            await engine.StartAsync(MicRequest(folder.Path));
            await Task.Delay(600);
            Assert.False(sawZeroSignal);
            await engine.StopAsync();
        }
        finally
        {
            await engine.DisposeAsync();
        }
    }

    [Fact]
    public void SpeakerCaptureMode_RoundTripsThroughSettingsStore_AndInvalidValueNormalizes()
    {
        string path = Path.Combine(Path.GetTempPath(), "sar-tests", "settings-mode-" + Guid.NewGuid().ToString("N") + ".json");
        try
        {
            var store = new SettingsStore(path);
            AppSettings settings = new() { SpeakerCaptureMode = SpeakerCaptureMode.Microphone, ConsentAcknowledged = true };
            store.Save(settings);
            AppSettings loaded = store.Load();
            Assert.Equal(SpeakerCaptureMode.Microphone, loaded.SpeakerCaptureMode);
            Assert.True(loaded.ConsentAcknowledged);

            var invalid = new AppSettings { SpeakerCaptureMode = (SpeakerCaptureMode)99 }.Normalize();
            Assert.Equal(SpeakerCaptureMode.SystemAudio, invalid.SpeakerCaptureMode);
        }
        finally
        {
            try { File.Delete(path); } catch { }
        }
    }
}
