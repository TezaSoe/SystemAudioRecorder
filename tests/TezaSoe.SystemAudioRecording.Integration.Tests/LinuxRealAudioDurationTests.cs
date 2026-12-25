using TezaSoe.SystemAudioRecording.Audio.Linux;
using TezaSoe.SystemAudioRecording.Core.Audio;
using TezaSoe.SystemAudioRecording.Core.Conversion;
using TezaSoe.SystemAudioRecording.Core.Models;
using TezaSoe.SystemAudioRecording.Core.Recording;
using Xunit;
using RecordingSourceKind = TezaSoe.SystemAudioRecording.Core.Models.RecordingSourceKind;

namespace TezaSoe.SystemAudioRecording.Integration.Tests;

/// <summary>
/// Real-audio duration accuracy (R6/R8) against a real PulseAudio server: a 5-second recording
/// must last 5 seconds within 300 ms. The original LinuxRealAudioEndToEndTests is read-only for
/// this task, so these tightened checks live in a separate file.
/// </summary>
public class LinuxRealAudioDurationTests
{
    private static string PactlPath => Environment.GetEnvironmentVariable("SAR_PACTL_PATH") ?? "pactl";
    private static string ParecPath => Environment.GetEnvironmentVariable("SAR_PAREC_PATH") ?? "parec";

    private static bool Enabled => Environment.GetEnvironmentVariable("SAR_REAL_PULSE") == "1";

    private static async Task<double> RecordFiveSecondsAsync(RecordingFormat format)
    {
        string stateDir = Path.Combine(Path.GetTempPath(), "sar_duration_tests", Guid.NewGuid().ToString("N"));
        string saveFolder = Path.Combine(stateDir, "recordings");
        Directory.CreateDirectory(saveFolder);
        try
        {
            string statePath = Path.Combine(stateDir, "modules.state");
            var backend = new LinuxAudioCaptureBackend(PactlPath, ParecPath, statePath);
            Assert.True(backend.Availability.IsSupported, backend.Availability.Reason);
            await using var engine = new RecordingEngine(backend, new AudioConversionService());
            var request = new RecordingRequest(
                saveFolder, OutputMode.Mixed, format, 192, 128,
                [new RecordingSourceRequest(RecordingSourceKind.System)]);
            await engine.StartAsync(request);
            await Task.Delay(5_000);
            RecordingResult result = await engine.StopAsync();
            Assert.True(result.Succeeded, result.Message);
            string output = Assert.Single(result.OutputPaths);

            using IAudioDecoder decoder = AudioCodecFactory.OpenDecoder(output);
            var buffer = new float[48_000 * 2];
            long totalFrames = 0;
            while (true)
            {
                int frames = decoder.Read(buffer, buffer.Length / 2);
                if (frames <= 0)
                    break;
                totalFrames += frames;
            }
            return totalFrames / 48_000.0;
        }
        finally
        {
            if (Directory.Exists(stateDir))
                Directory.Delete(stateDir, recursive: true);
        }
    }

    [Fact]
    public async Task FiveSecondWavRecording_DurationWithin300ms()
    {
        Assert.SkipUnless(Enabled, "Set SAR_REAL_PULSE=1 with a running PulseAudio server to run this test.");
        double duration = await RecordFiveSecondsAsync(RecordingFormat.Wav);
        Assert.InRange(duration, 4.7, 5.3);
    }

    [Fact]
    public async Task FiveSecondMp3Recording_DurationWithin300ms()
    {
        Assert.SkipUnless(Enabled, "Set SAR_REAL_PULSE=1 with a running PulseAudio server to run this test.");
        double duration = await RecordFiveSecondsAsync(RecordingFormat.Mp3);
        Assert.InRange(duration, 4.7, 5.3);
    }
}
