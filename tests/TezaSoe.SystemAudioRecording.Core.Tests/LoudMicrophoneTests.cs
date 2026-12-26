using System.Diagnostics;
using TezaSoe.SystemAudioRecording.Core.Audio;
using TezaSoe.SystemAudioRecording.Core.Conversion;
using TezaSoe.SystemAudioRecording.Core.Models;
using TezaSoe.SystemAudioRecording.Core.Recording;
using Xunit;

namespace TezaSoe.SystemAudioRecording.Core.Tests;

public class LoudMicrophoneTests
{
    private const int Rate = 48_000;
    private const string WarningText =
        "The microphone is too loud and the recording is distorted. Lower the input volume in the sound settings of your computer.";

    private static FakeAudioCaptureBackend Backend(Func<RecordingSourceKind, long, double> amplitudeAtFrame) =>
        new(new FakeBackendOptions(
            SystemToneHz: 440,
            MicrophoneToneHz: 220,
            Amplitude: 0.2,
            AmplitudeCeiling: 2.0,
            AmplitudeAtFrame: amplitudeAtFrame,
            BlockFrames: 4800,
            IntervalMilliseconds: 10));

    private static RecordingRequest Request(string folder) => new(
        folder,
        OutputMode.Separate,
        RecordingFormat.Wav,
        192,
        96,
        [
            new RecordingSourceRequest(RecordingSourceKind.System),
            new RecordingSourceRequest(RecordingSourceKind.Microphone),
        ]);

    private static async Task WaitUntilAsync(Func<bool> condition, int timeoutMilliseconds, string what)
    {
        long deadline = Stopwatch.GetTimestamp() + timeoutMilliseconds * Stopwatch.Frequency / 1000;
        while (!condition())
        {
            if (Stopwatch.GetTimestamp() >= deadline)
                throw new TimeoutException($"Condition was not met in time: {what}");
            await Task.Delay(10);
        }
    }

    private static long MaxGeneratedFrames(FakeAudioCaptureBackend backend)
    {
        long max = 0;
        foreach (FakeAudioSource source in backend.CreatedSources)
            max = Math.Max(max, source.TotalGeneratedFrames);
        return max;
    }

    private static async Task<List<RecordingMessage>> RunAsync(
        FakeAudioCaptureBackend backend,
        long framesToGenerate,
        List<bool>? loudStates = null)
    {
        using var folder = new TempFolder();
        var engine = new RecordingEngine(backend, new AudioConversionService(), silenceSeconds: 30, zeroSignalSeconds: 30);
        var messages = new List<RecordingMessage>();
        engine.Message += message =>
        {
            lock (messages)
                messages.Add(message);
        };
        if (loudStates is not null)
        {
            engine.StatusUpdated += status =>
            {
                foreach (TrackStatus track in status.Tracks)
                {
                    if (track.DisplayName.Contains("Microphone", StringComparison.OrdinalIgnoreCase)
                        || track.SourceKey.Contains("microphone", StringComparison.OrdinalIgnoreCase))
                    {
                        lock (loudStates)
                            loudStates.Add(track.IsMicrophoneTooLoud);
                    }
                }
            };
        }

        try
        {
            await engine.StartAsync(Request(folder.Path));
            await WaitUntilAsync(() => MaxGeneratedFrames(backend) >= framesToGenerate, 8_000, $"{framesToGenerate} frames");
            await Task.Delay(250);
            await engine.StopAsync();
        }
        finally
        {
            await engine.DisposeAsync();
        }
        return messages;
    }

    [Fact]
    public async Task ConstantToneAboveFullScale_WarnsAfterExpectedWindows()
    {
        var backend = Backend((kind, frame) => kind == RecordingSourceKind.Microphone ? 1.5 : 0.2);
        long framesAtWarning = -1;
        var messages = new List<RecordingMessage>();
        using var folder = new TempFolder();
        var engine = new RecordingEngine(backend, new AudioConversionService(), silenceSeconds: 30, zeroSignalSeconds: 30);
        engine.Message += message =>
        {
            lock (messages)
                messages.Add(message);
            if (framesAtWarning < 0)
                framesAtWarning = MaxGeneratedFrames(backend);
        };
        try
        {
            await engine.StartAsync(Request(folder.Path));
            await WaitUntilAsync(() => MaxGeneratedFrames(backend) >= 3 * Rate, 4_000, "three seconds of audio");
            MessageBox(messages, shouldContain: false);
            await WaitUntilAsync(() => { lock (messages) return messages.Count > 0; }, 4_000, "loud warning");
            RecordingMessage warning;
            lock (messages)
                warning = Assert.Single(messages);
            Assert.Equal(FaultKind.MicrophoneTooLoud, warning.Kind);
            Assert.Equal(RecordingSourceKind.Microphone, warning.SourceKind);
            Assert.True(warning.IsWarning);
            Assert.Equal(WarningText, warning.Text);
            Assert.InRange(framesAtWarning, 5 * Rate - 2 * 4800, 6 * Rate);
            await engine.StopAsync();
        }
        finally
        {
            await engine.DisposeAsync();
        }
    }

    private static void MessageBox(List<RecordingMessage> messages, bool shouldContain)
    {
        lock (messages)
            Assert.Equal(shouldContain, messages.Count > 0);
    }

    [Fact]
    public async Task ExactlyTwoClippedWindows_DoNotWarn()
    {
        var backend = Backend((kind, frame) =>
            kind == RecordingSourceKind.Microphone && frame >= 2 * Rate && frame < 4 * Rate ? 1.5 : 0.2);
        var messages = await RunAsync(backend, 7 * Rate);
        Assert.Empty(messages);
    }

    [Fact]
    public async Task PopInFirstTwoSeconds_AndAfterResume_DoesNotWarn()
    {
        var backend = Backend((kind, frame) =>
            kind == RecordingSourceKind.Microphone && frame < Rate ? 1.5 : 0.2);
        using var folder = new TempFolder();
        var engine = new RecordingEngine(backend, new AudioConversionService(), silenceSeconds: 30, zeroSignalSeconds: 30);
        var messages = new List<RecordingMessage>();
        engine.Message += message =>
        {
            lock (messages)
                messages.Add(message);
        };
        try
        {
            await engine.StartAsync(Request(folder.Path));
            await WaitUntilAsync(() => MaxGeneratedFrames(backend) >= 4 * Rate, 4_000, "four seconds before pause");
            await engine.PauseAsync();
            long beforeResume = MaxGeneratedFrames(backend);
            await engine.ResumeAsync();
            await WaitUntilAsync(() => MaxGeneratedFrames(backend) >= beforeResume + 3 * Rate, 4_000, "three seconds after resume");
            await Task.Delay(250);
            await engine.StopAsync();
            Assert.Empty(messages);
        }
        finally
        {
            await engine.DisposeAsync();
        }
    }

    [Fact]
    public async Task LoudUnclippedTone_DoesNotWarn()
    {
        var backend = Backend((kind, frame) => kind == RecordingSourceKind.Microphone ? 0.95 : 0.2);
        var messages = await RunAsync(backend, 7 * Rate);
        Assert.Empty(messages);
    }

    [Fact]
    public async Task ClippedSystemTrack_DoesNotWarn()
    {
        var backend = Backend((kind, frame) => kind == RecordingSourceKind.System ? 1.5 : 0.2);
        var messages = await RunAsync(backend, 7 * Rate);
        Assert.Empty(messages);
    }

    [Fact]
    public async Task LongClippedRecording_EmitsOneWarningOnly()
    {
        var backend = Backend((kind, frame) => kind == RecordingSourceKind.Microphone ? 1.5 : 0.2);
        var messages = await RunAsync(backend, 9 * Rate);
        Assert.Single(messages);
        Assert.Equal(FaultKind.MicrophoneTooLoud, messages[0].Kind);
    }

    [Fact]
    public async Task WarningClearsAfterTenCleanWindows()
    {
        var backend = Backend((kind, frame) =>
            kind == RecordingSourceKind.Microphone && frame < 5 * Rate ? 1.5 : 0.2);
        var loudStates = new List<bool>();
        var messages = await RunAsync(backend, 17 * Rate, loudStates);
        Assert.Single(messages);
        bool sawLoud = false;
        bool sawClearedAfterLoud = false;
        lock (loudStates)
        {
            foreach (bool loud in loudStates)
            {
                if (loud)
                    sawLoud = true;
                else if (sawLoud)
                    sawClearedAfterLoud = true;
            }
        }
        Assert.True(sawLoud, "Expected the loud state to be reported after clipped windows.");
        Assert.True(sawClearedAfterLoud, "Expected the loud state to clear after ten clean windows.");
    }
}
