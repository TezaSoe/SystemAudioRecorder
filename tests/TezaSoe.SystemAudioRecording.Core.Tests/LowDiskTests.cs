using TezaSoe.SystemAudioRecording.Core.Audio;
using TezaSoe.SystemAudioRecording.Core.Conversion;
using TezaSoe.SystemAudioRecording.Core.Models;
using TezaSoe.SystemAudioRecording.Core.Recording;
using Xunit;

namespace TezaSoe.SystemAudioRecording.Core.Tests;

public class LowDiskTests
{
    private sealed class MutableDiskSpaceProvider : IDiskSpaceProvider
    {
        public long AvailableBytes { get; set; } = long.MaxValue;
        public long GetAvailableBytes(string folder) => AvailableBytes;
    }

    private static async Task WaitUntilAsync(Func<bool> condition, int timeoutMilliseconds = 5_000)
    {
        long deadline = Environment.TickCount64 + timeoutMilliseconds;
        while (!condition())
        {
            if (Environment.TickCount64 > deadline)
                throw new TimeoutException("Condition was not met in time.");
            await Task.Delay(20);
        }
    }

    [Fact]
    public async Task LowDisk_WarnsThenStopsCleanlyWithValidRecording()
    {
        using var folder = new TempFolder();
        var probe = new MutableDiskSpaceProvider();
        var backend = new FakeAudioCaptureBackend(new FakeBackendOptions(SystemToneHz: 440, Amplitude: 0.4));
        var engine = new RecordingEngine(
            backend,
            new AudioConversionService(),
            diskSpace: probe,
            lowDiskWarnBytes: 200L * 1024 * 1024,
            lowDiskStopBytes: 20L * 1024 * 1024,
            diskCheckInterval: TimeSpan.FromMilliseconds(20));
        var messages = new List<RecordingMessage>();
        var completed = new TaskCompletionSource<RecordingResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        engine.Message += message => messages.Add(message);
        engine.Completed += result => completed.TrySetResult(result);
        try
        {
            var request = new RecordingRequest(
                folder.Path,
                OutputMode.Separate,
                RecordingFormat.Wav,
                AppConstants.DefaultMp3BitrateKbps,
                AppConstants.DefaultOpusBitrateKbps,
                [new RecordingSourceRequest(RecordingSourceKind.System)]);

            await engine.StartAsync(request);
            await Task.Delay(200);
            Assert.Empty(messages);

            probe.AvailableBytes = 100L * 1024 * 1024;
            await WaitUntilAsync(() => messages.Any(m => m.Text.Contains("Disk space is low", StringComparison.Ordinal)));
            Assert.Equal(RecordingState.Recording, engine.State);

            probe.AvailableBytes = 5L * 1024 * 1024;
            RecordingResult result = await completed.Task.WaitAsync(TimeSpan.FromSeconds(10));

            Assert.True(result.Succeeded, result.Message);
            Assert.Equal(RecordingState.Completed, engine.State);
            Assert.Contains(messages, m => m.Text.Contains("stopped safely", StringComparison.OrdinalIgnoreCase));
            string output = Assert.Single(result.OutputPaths);
            using var reader = new WavReader(output);
            Assert.True(reader.Duration > TimeSpan.Zero);
            Assert.True(TestAudio.AmplitudeAt(reader.ReadAllForTests(), 440) > 0.1);
        }
        finally
        {
            await engine.DisposeAsync();
        }
    }
}
