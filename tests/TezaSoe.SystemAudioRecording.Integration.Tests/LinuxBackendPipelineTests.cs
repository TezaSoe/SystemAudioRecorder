using System.Diagnostics;
using TezaSoe.SystemAudioRecording.Audio.Linux;
using TezaSoe.SystemAudioRecording.Core;
using TezaSoe.SystemAudioRecording.Core.Audio;
using TezaSoe.SystemAudioRecording.Core.Conversion;
using TezaSoe.SystemAudioRecording.Core.Models;
using TezaSoe.SystemAudioRecording.Core.Recording;
using Xunit;

namespace TezaSoe.SystemAudioRecording.Integration.Tests;

public class LinuxBackendPipelineTests
{
    private const string FakePactl = """
        #!/usr/bin/env python3
        import json, os, sys
        args = sys.argv[1:]
        log = os.environ.get("SAR_FAKE_PACTL_LOG")
        if log:
            with open(log, "a") as f:
                f.write(" ".join(args) + "\n")
        if args == ["info"]:
            print("Server Name: fake")
            print("Default Sink: sar_out")
            print("Default Source: sar_mic")
            sys.exit(0)
        if len(args) >= 4 and args[0] == "-f" and args[1] == "json":
            what = args[3]
            if what == "sinks":
                print(json.dumps([{"index": 0, "name": "sar_out", "description": "Fake Speaker"}]))
            elif what == "sources":
                print(json.dumps([
                    {"index": 1, "name": "sar_mic", "description": "Fake Mic"},
                    {"index": 2, "name": "sar_out.monitor", "description": "Monitor of Fake Speaker", "monitor_of_sink": 0},
                ]))
            elif what == "sink-inputs":
                print(json.dumps([{
                    "index": 10, "sink": 0, "corked": False,
                    "properties": {
                        "application.name": "FakePlayer",
                        "media.name": "Playback",
                        "application.process.binary": "fakeplayer",
                        "application.process.id": "1234",
                    },
                }]))
            sys.exit(0)
        if args[:1] == ["load-module"]:
            print("77")
            sys.exit(0)
        sys.exit(0)
        """;

    private const string FakeParec = """
        #!/usr/bin/env python3
        import math, os, signal, sys, time
        signal.signal(signal.SIGTERM, lambda *a: sys.exit(0))
        # This fake server does not support per-stream monitoring, so single-app capture
        # must take the null-sink fallback after its runtime probe fails.
        if any(a.startswith("--monitor-stream=") for a in sys.argv[1:]):
            sys.stderr.write("Failure: Not supported\n")
            sys.exit(1)
        rate, freq, amp = 48000, 440.0, 0.4
        with open(os.path.join(os.path.dirname(os.path.abspath(__file__)), "parec_start_ns"), "w") as f:
            f.write(str(time.monotonic_ns()))
        buf = bytearray(960 * 4)
        i = 0
        start = time.monotonic()
        while time.monotonic() - start < 30:
            for f in range(960):
                v = int(math.sin(2 * math.pi * freq * ((i + f) % rate) / rate) * amp * 32767)
                b = v.to_bytes(2, "little", signed=True)
                buf[f * 4:f * 4 + 2] = b
                buf[f * 4 + 2:f * 4 + 4] = b
            i += 960
            os.write(1, bytes(buf))
            time.sleep(960 / rate)
        """;

    private sealed class FakeTools : IDisposable
    {
        public FakeTools()
        {
            Root = Path.Combine(Path.GetTempPath(), "sar-integration", Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(Root);
            Pactl = WriteExecutable("pactl", FakePactl);
            Parec = WriteExecutable("parec", FakeParec);
            LogPath = Path.Combine(Root, "pactl.log");
            Environment.SetEnvironmentVariable("SAR_FAKE_PACTL_LOG", LogPath);
        }

        public string Root { get; }
        public string Pactl { get; }
        public string Parec { get; }
        public string LogPath { get; }
        public string SaveFolder
        {
            get
            {
                string path = Path.Combine(Root, "recordings");
                Directory.CreateDirectory(path);
                return path;
            }
        }

        private string WriteExecutable(string name, string content)
        {
            string path = Path.Combine(Root, name);
            File.WriteAllText(path, content);
            File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            return path;
        }

        public void Dispose()
        {
            Environment.SetEnvironmentVariable("SAR_FAKE_PACTL_LOG", null);
            try
            {
                if (Directory.Exists(Root))
                    Directory.Delete(Root, recursive: true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
            }
        }
    }

    private static RecordingRequest Request(string folder, params RecordingSourceRequest[] sources) =>
        new(folder, OutputMode.Mixed, RecordingFormat.Wav, AppConstants.DefaultMp3BitrateKbps, AppConstants.DefaultOpusBitrateKbps, sources);

    // A source's startup latency (discovery and the parec process launch) is leading silence on
    // the track (A1), but only as much as the source actually took to start. Counting up to the
    // first non-silent frame alone would hide audio lost at the start of the recording.
    private static int LeadingSilenceFrames(float[] stereo)
    {
        int frames = stereo.Length / 2;
        int start = 0;
        while (start < frames && Math.Abs(stereo[start * 2]) <= 0.01f && Math.Abs(stereo[start * 2 + 1]) <= 0.01f)
            start++;
        return start;
    }

    private const double LeadingSilenceMarginSeconds = 0.1;

    private static double AmplitudeAt(float[] stereo, double frequency)
    {
        int frames = stereo.Length / 2;
        double real = 0, imaginary = 0, weightSum = 0;
        for (int i = 0; i < frames; i++)
        {
            double window = 0.5 - 0.5 * Math.Cos(2 * Math.PI * i / (frames - 1));
            double sample = stereo[i * 2] * window;
            double angle = 2 * Math.PI * frequency * i / 48_000;
            real += sample * Math.Cos(angle);
            imaginary -= sample * Math.Sin(angle);
            weightSum += window;
        }

        return 2 * Math.Sqrt(real * real + imaginary * imaginary) / weightSum;
    }

    private static async Task<(RecordingResult Result, float[] Samples)> RecordWavAsync(RecordingSourceRequest source)
    {
        using var tools = new FakeTools();
        var backend = new LinuxAudioCaptureBackend(tools.Pactl, tools.Parec);
        Assert.True(backend.Availability.IsSupported, backend.Availability.Reason);
        var engine = new RecordingEngine(backend, new AudioConversionService());
        try
        {
            long recordStartTicks = Stopwatch.GetTimestamp();
            await engine.StartAsync(Request(tools.SaveFolder, source));
            await Task.Delay(1_400);
            RecordingResult result = await engine.StopAsync();
            Assert.True(result.Succeeded, result.Message);
            Assert.Equal(RecordingState.Completed, engine.State);
            string wav = Assert.Single(result.OutputPaths, p => p.EndsWith(".wav", StringComparison.OrdinalIgnoreCase));
            Assert.True(File.Exists(wav), $"Missing output file {wav}");
            using var reader = new WavReader(wav);
            Assert.InRange(reader.Duration.TotalSeconds, 0.8, 2.5);
            var samples = new float[reader.FrameCount * 2];
            int read = reader.ReadFrames(samples, (int)reader.FrameCount);
            Assert.Equal(reader.FrameCount, read);
            // Leading silence may cover the source's own measured startup (its process launch) plus a
            // small margin; anything beyond that is audio that was lost at the start of the recording.
            long parecStartNs = long.Parse(File.ReadAllText(Path.Combine(tools.Root, "parec_start_ns")));
            double clockRatio = Stopwatch.Frequency / 1_000_000_000.0;
            double measuredStartupSeconds = Math.Max(0, parecStartNs * clockRatio - recordStartTicks) / Stopwatch.Frequency;
            int leadingFrames = LeadingSilenceFrames(samples);
            double leadingSeconds = leadingFrames / 48_000.0;
            double allowedSeconds = measuredStartupSeconds + LeadingSilenceMarginSeconds;
            Assert.True(leadingSeconds <= allowedSeconds,
                $"Leading silence {leadingSeconds * 1000:F0} ms exceeds the source's measured startup " +
                $"{measuredStartupSeconds * 1000:F0} ms plus {LeadingSilenceMarginSeconds * 1000:F0} ms " +
                $"({allowedSeconds * 1000:F0} ms): audio at the start was lost.");
            float[] audio = leadingFrames == 0 ? samples : samples.AsSpan(leadingFrames * 2).ToArray();
            Assert.True(audio.Length / 2 >= 24_000,
                $"Too little audio after the source's leading silence: {audio.Length / 2 / 48_000.0:F2} s.");
            return (result, audio);
        }
        finally
        {
            await engine.DisposeAsync();
        }
    }

    [Fact]
    public async Task WholeSystemRecording_ThroughLinuxBackend_WritesToneToWav()
    {
        (_, float[] samples) = await RecordWavAsync(new RecordingSourceRequest(RecordingSourceKind.System));
        Assert.InRange(AmplitudeAt(samples, 440), 0.25, 0.55);
        Assert.True(AmplitudeAt(samples, 1000) < 0.05);
    }

    [Fact]
    public async Task MicrophoneRecording_ThroughLinuxBackend_WritesToneToWav()
    {
        (_, float[] samples) = await RecordWavAsync(new RecordingSourceRequest(RecordingSourceKind.Microphone));
        Assert.InRange(AmplitudeAt(samples, 440), 0.25, 0.55);
    }

    [Fact]
    public async Task ApplicationRecording_WithoutMonitorStreamSupport_MovesStreamToPrivateSinkAndCleansUp()
    {
        using var tools = new FakeTools();
        var backend = new LinuxAudioCaptureBackend(tools.Pactl, tools.Parec);
        var engine = new RecordingEngine(backend, new AudioConversionService());
        try
        {
            long recordStartTicks = Stopwatch.GetTimestamp();
            await engine.StartAsync(Request(tools.SaveFolder,
                new RecordingSourceRequest(RecordingSourceKind.Application, ApplicationId: "pulse:FakePlayer", ApplicationName: "FakePlayer")));
            await Task.Delay(1_400);
            RecordingResult result = await engine.StopAsync();
            Assert.True(result.Succeeded, result.Message);
            string wav = Assert.Single(result.OutputPaths, p => p.EndsWith(".wav", StringComparison.OrdinalIgnoreCase));
            using var reader = new WavReader(wav);
            Assert.InRange(reader.Duration.TotalSeconds, 0.8, 2.5);
            var samples = new float[reader.FrameCount * 2];
            reader.ReadFrames(samples, (int)reader.FrameCount);
            // Leading silence may cover the source's own measured startup (its process launch) plus a
            // small margin; anything beyond that is audio that was lost at the start of the recording.
            long parecStartNs = long.Parse(File.ReadAllText(Path.Combine(tools.Root, "parec_start_ns")));
            double clockRatio = Stopwatch.Frequency / 1_000_000_000.0;
            double measuredStartupSeconds = Math.Max(0, parecStartNs * clockRatio - recordStartTicks) / Stopwatch.Frequency;
            int leadingFrames = LeadingSilenceFrames(samples);
            double leadingSeconds = leadingFrames / 48_000.0;
            double allowedSeconds = measuredStartupSeconds + LeadingSilenceMarginSeconds;
            Assert.True(leadingSeconds <= allowedSeconds,
                $"Leading silence {leadingSeconds * 1000:F0} ms exceeds the source's measured startup " +
                $"{measuredStartupSeconds * 1000:F0} ms plus {LeadingSilenceMarginSeconds * 1000:F0} ms " +
                $"({allowedSeconds * 1000:F0} ms): audio at the start was lost.");
            float[] audio = leadingFrames == 0 ? samples : samples.AsSpan(leadingFrames * 2).ToArray();
            Assert.True(audio.Length / 2 >= 24_000,
                $"Too little audio after the source's leading silence: {audio.Length / 2 / 48_000.0:F2} s.");
            Assert.InRange(AmplitudeAt(audio, 440), 0.25, 0.55);

            string calls = File.ReadAllText(tools.LogPath);
            Assert.Contains("load-module module-null-sink", calls);
            Assert.Contains("load-module module-loopback", calls);
            Assert.Contains("move-sink-input 10", calls);
            Assert.Contains("unload-module 77", calls);
        }
        finally
        {
            await engine.DisposeAsync();
        }
    }
}
