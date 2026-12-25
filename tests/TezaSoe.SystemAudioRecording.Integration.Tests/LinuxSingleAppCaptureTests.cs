using System.Diagnostics;
using System.Text.Json;
using TezaSoe.SystemAudioRecording.Audio.Linux;
using TezaSoe.SystemAudioRecording.Core;
using TezaSoe.SystemAudioRecording.Core.Audio;
using TezaSoe.SystemAudioRecording.Core.Conversion;
using TezaSoe.SystemAudioRecording.Core.Models;
using TezaSoe.SystemAudioRecording.Core.Recording;
using Xunit;

namespace TezaSoe.SystemAudioRecording.Integration.Tests;

/// <summary>
/// Deterministic tests for single-app capture on Linux using scripted pactl/parec doubles that model
/// PulseAudio's monitor streams (a parec --monitor-stream process exits when its sink-input goes away).
/// Real-audio proof lives in LinuxRealAudioEndToEndTests.
/// </summary>
public class LinuxSingleAppCaptureTests
{
    private const string FakePactl = """
        #!/usr/bin/env python3
        import json, os, sys
        args = sys.argv[1:]
        log = os.environ.get("SAR_SA_PACTL_LOG")
        if log:
            with open(log, "a") as f:
                f.write(" ".join(args) + "\n")
        state_path = os.environ["SAR_SA_STATE"]
        def load():
            with open(state_path) as f:
                return json.load(f)
        if args == ["info"]:
            st = load()
            print("Server Name: " + st.get("server", "pulseaudio"))
            print("Default Sink: " + st.get("default_sink", "sar_out"))
            print("Default Source: sar_mic")
            sys.exit(0)
        if len(args) >= 4 and args[0] == "-f" and args[1] == "json":
            st = load()
            what = args[3]
            if what == "sinks":
                print(json.dumps([{"index": s["index"], "name": s["name"], "description": s.get("description", s["name"])} for s in st.get("sinks", [])]))
            elif what == "sources":
                print(json.dumps([
                    {"index": 99, "name": "sar_mic", "description": "Fake Mic"},
                    {"index": 98, "name": "sar_out.monitor", "description": "Monitor of Fake Speaker", "monitor_of_sink": 0},
                ]))
            elif what == "sink-inputs":
                print(json.dumps([{
                    "index": i["index"], "sink": i.get("sink", 0), "corked": i.get("corked", False),
                    "properties": {
                        "application.name": i["app"],
                        "media.name": "Playback",
                        "application.process.binary": i["app"].lower(),
                        "application.process.id": str(i["pid"]),
                    },
                } for i in st.get("sink_inputs", [])]))
            sys.exit(0)
        if args[:1] == ["load-module"]:
            print(str(load().get("next_module_id", 70)))
            sys.exit(0)
        sys.exit(0)
        """;

    private const string FakeParec = """
        #!/usr/bin/env python3
        import json, math, os, signal, sys, time
        signal.signal(signal.SIGTERM, lambda *a: sys.exit(0))
        args = sys.argv[1:]
        monitor = None
        for a in args:
            if a.startswith("--monitor-stream="):
                monitor = int(a.split("=", 1)[1])
        log = os.environ.get("SAR_SA_PAREC_LOG")
        if log:
            with open(log, "a") as f:
                f.write(" ".join(args) + "\n")
        state_path = os.environ["SAR_SA_STATE"]
        def freq_for():
            with open(state_path) as f:
                st = json.load(f)
            if monitor is None:
                return 440.0
            for i in st.get("sink_inputs", []):
                if i["index"] == monitor:
                    return float(i.get("freq", 440.0))
            return None
        if monitor is not None:
            with open(state_path) as f:
                if not json.load(f).get("monitor_stream", True):
                    sys.stderr.write("Failure: Not supported\n")
                    sys.exit(1)
        freq = freq_for()
        if freq is None:
            sys.exit(1)
        rate, amp = 48000, 0.4
        buf = bytearray(960 * 4)
        n = 0
        start = time.monotonic()
        while time.monotonic() - start < 60:
            if freq_for() is None:
                sys.exit(1)
            for f in range(960):
                v = int(math.sin(2 * math.pi * freq * ((n + f) % rate) / rate) * amp * 32767)
                b = v.to_bytes(2, "little", signed=True)
                buf[f * 4:f * 4 + 2] = b
                buf[f * 4 + 2:f * 4 + 4] = b
            n += 960
            os.write(1, bytes(buf))
            # Real time by the wall clock, 120 ms ahead for the prebuffer; after a
            # delay it catches up.
            wait = start + n / rate - 0.12 - time.monotonic()
            if wait > 0:
                time.sleep(wait)
        """;

    private sealed record FakeInput(int Index, int Sink, string App, int Pid, double Freq);

    private sealed class TimestampSink : IAudioSink
    {
        public List<(long Frame, long TimestampTicks, int Frames)> Writes { get; } = [];
        public long DroppedFrames => 0;

        public bool Write(ReadOnlySpan<float> stereoMix, long firstFrame, long startTimestampTicks, int sampleRate, int channels)
        {
            int frames = stereoMix.Length / Math.Max(1, channels);
            lock (Writes)
                Writes.Add((firstFrame, startTimestampTicks, frames));
            return true;
        }
    }

    private sealed class FakeWorld : IDisposable
    {
        private static readonly object FileLock = new();

        public FakeWorld()
        {
            Root = Path.Combine(Path.GetTempPath(), "sar-single-app", Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(Root);
            StatePath = Path.Combine(Root, "state.json");
            LogPath = Path.Combine(Root, "pactl.log");
            ParecLogPath = Path.Combine(Root, "parec.log");
            StateHandlePath = Path.Combine(Root, "capture-modules.txt");
            Pactl = WriteExecutable("pactl", FakePactl);
            Parec = WriteExecutable("parec", FakeParec);
            Environment.SetEnvironmentVariable("SAR_SA_STATE", StatePath);
            Environment.SetEnvironmentVariable("SAR_SA_PACTL_LOG", LogPath);
            Environment.SetEnvironmentVariable("SAR_SA_PAREC_LOG", ParecLogPath);
            SaveFolder = Path.Combine(Root, "recordings");
            Directory.CreateDirectory(SaveFolder);
            SetState("pulseaudio", []);
        }

        public string Root { get; }
        public string StatePath { get; }
        public string LogPath { get; }
        public string ParecLogPath { get; }
        public string StateHandlePath { get; }
        public string Pactl { get; }
        public string Parec { get; }
        public string SaveFolder { get; }

        public void SetState(string server, FakeInput[] inputs, string[]? extraSinks = null, bool monitorStream = true)
        {
            var sinks = new List<object>
            {
                new { index = 0, name = "sar_out", description = "Fake Speaker" },
            };
            foreach (string sink in extraSinks ?? [])
                sinks.Add(new { index = 5, name = sink, description = "SAR-Capture" });
            var body = new
            {
                server,
                default_sink = "sar_out",
                sinks,
                sink_inputs = inputs.Select(i => new { index = i.Index, sink = i.Sink, app = i.App, pid = i.Pid, freq = i.Freq }),
                next_module_id = 70,
                monitor_stream = monitorStream,
            };
            lock (FileLock)
            {
                string temp = StatePath + "." + Guid.NewGuid().ToString("N") + ".tmp";
                File.WriteAllText(temp, JsonSerializer.Serialize(body));
                File.Move(temp, StatePath, overwrite: true);
            }
        }

        public string ReadPactlLog() => File.Exists(LogPath) ? File.ReadAllText(LogPath) : "";
        public string ReadParecLog() => File.Exists(ParecLogPath) ? File.ReadAllText(ParecLogPath) : "";

        private string WriteExecutable(string name, string content)
        {
            string path = Path.Combine(Root, name);
            File.WriteAllText(path, content);
            File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            return path;
        }

        public void Dispose()
        {
            foreach (string name in new[] { "SAR_SA_STATE", "SAR_SA_PACTL_LOG", "SAR_SA_PAREC_LOG" })
                Environment.SetEnvironmentVariable(name, null);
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

    private static RecordingSourceRequest AppRequest(string appKey) =>
        new(RecordingSourceKind.Application, ApplicationId: "pulse:" + appKey, ApplicationName: appKey);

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

    private static float[] Segment(float[] stereo, double startSeconds, double endSeconds)
    {
        int totalFrames = stereo.Length / 2;
        int start = Math.Clamp((int)(startSeconds * 48_000), 0, totalFrames);
        int end = Math.Clamp((int)(endSeconds * 48_000), start, totalFrames);
        var segment = new float[(end - start) * 2];
        Array.Copy(stereo, start * 2, segment, 0, segment.Length);
        return segment;
    }

    private static double Rms(float[] stereo)
    {
        double sum = 0;
        foreach (float sample in stereo)
            sum += sample * sample;
        return stereo.Length == 0 ? 0 : Math.Sqrt(sum / stereo.Length);
    }

    private static (RecordingResult Result, float[] Samples) ReadResult(string wav, RecordingResult result)
    {
        Assert.True(File.Exists(wav), $"Missing output file {wav}");
        using var reader = new WavReader(wav);
        var samples = new float[reader.FrameCount * 2];
        int read = reader.ReadFrames(samples, (int)reader.FrameCount);
        Assert.Equal(reader.FrameCount, read);
        return (result, samples);
    }

    [Fact]
    public void MonitorStreamSupport_IsLimitedToRealPulseAudio()
    {
        Assert.True(PulseClient.SupportsMonitorStream("pulseaudio"));
        Assert.True(PulseClient.SupportsMonitorStream("PulseAudio"));
        Assert.False(PulseClient.SupportsMonitorStream("PulseAudio (on PipeWire 0.3.65)"));
        Assert.False(PulseClient.SupportsMonitorStream("fake"));
        Assert.False(PulseClient.SupportsMonitorStream(""));
        Assert.False(PulseClient.SupportsMonitorStream(null));
    }

    [Fact]
    public async Task DirectMonitor_LateStreamDoesNotJumpTrackTimestamps()
    {
        using var world = new FakeWorld();
        world.SetState("pulseaudio", [new FakeInput(10, 0, "FakePlayer", Environment.ProcessId, 440)]);
        using var source = new PulseMonitorStreamSource(new PulseClient(world.Pactl), world.Parec, "FakePlayer", "FakePlayer");
        var sink = new TimestampSink();
        source.Start(sink);
        await Task.Delay(700, TestContext.Current.CancellationToken);
        world.SetState("pulseaudio", [
            new FakeInput(10, 0, "FakePlayer", Environment.ProcessId, 440),
            new FakeInput(11, 0, "FakePlayer", Environment.ProcessId, 1000),
        ]);
        await Task.Delay(900, TestContext.Current.CancellationToken);
        source.Stop();

        long[] timestamps = sink.Writes.Select(w => w.TimestampTicks).ToArray();
        Assert.True(timestamps.Length > 30, $"Too few writes: {timestamps.Length}");
        double maxStepSeconds = 0;
        for (int i = 1; i < timestamps.Length; i++)
            maxStepSeconds = Math.Max(maxStepSeconds, Math.Abs(timestamps[i] - timestamps[i - 1]) / (double)Stopwatch.Frequency);
        Assert.True(maxStepSeconds < 0.06,
            $"A stream joining mid-recording must not jump the track timestamp; largest step was {maxStepSeconds:F3} s.");
    }

    [Fact]
    public async Task DirectMonitor_UsesMonitorStreamAndLeavesRoutingUntouched()
    {
        using var world = new FakeWorld();
        world.SetState("pulseaudio", [new FakeInput(10, 0, "FakePlayer", Environment.ProcessId, 440)]);
        var backend = new LinuxAudioCaptureBackend(world.Pactl, world.Parec, world.StateHandlePath);
        Assert.True(backend.Availability.IsSupported, backend.Availability.Reason);
        var engine = new RecordingEngine(backend, new AudioConversionService());
        try
        {
            await engine.StartAsync(Request(world.SaveFolder, AppRequest("FakePlayer")));
            await Task.Delay(1_300);
            RecordingResult result = await engine.StopAsync();
            Assert.True(result.Succeeded, result.Message);
            string wav = Assert.Single(result.OutputPaths, p => p.EndsWith(".wav", StringComparison.OrdinalIgnoreCase));
            (_, float[] samples) = ReadResult(wav, result);
            double duration = samples.Length / 2.0 / 48_000;
            Assert.InRange(duration, 0.8, 2.5);
            Assert.InRange(AmplitudeAt(Segment(samples, 0.2, Math.Min(0.9, duration - 0.05)), 440), 0.25, 0.55);

            string parecLog = world.ReadParecLog();
            Assert.Contains("--monitor-stream=10", parecLog);
            Assert.Contains("--device=sar_out.monitor", parecLog);

            string pactlLog = world.ReadPactlLog();
            Assert.DoesNotContain("load-module", pactlLog);
            Assert.DoesNotContain("move-sink-input", pactlLog);
            Assert.DoesNotContain("unload-module", pactlLog);
            Assert.False(File.Exists(world.StateHandlePath));
        }
        finally
        {
            await engine.DisposeAsync();
        }
    }

    [Fact]
    public async Task DirectMonitor_ContinuesWithSilenceWhenAppStops_AndEndsOnlyWhenAppExits()
    {
        using var world = new FakeWorld();
        using Process app = Process.Start(new ProcessStartInfo("sleep", "60") { UseShellExecute = false })!;
        int appPid = app.Id;
        Assert.True(ProcessLiveness.IsAlive(appPid));
        world.SetState("pulseaudio", [new FakeInput(10, 0, "FakePlayer", appPid, 440)]);
        var backend = new LinuxAudioCaptureBackend(world.Pactl, world.Parec, world.StateHandlePath);
        var engine = new RecordingEngine(backend, new AudioConversionService());
        var completed = new TaskCompletionSource<RecordingResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        engine.Completed += result => completed.TrySetResult(result);
        try
        {
            await engine.StartAsync(Request(world.SaveFolder, AppRequest("FakePlayer")));

            // 0.0-1.0 s: app plays 440 Hz.
            await Task.Delay(1_000);

            // 1.0-2.2 s: the app stops playing but its process stays alive -> silence, recording continues.
            world.SetState("pulseaudio", []);
            await Task.Delay(1_200);

            // 2.2-3.4 s: the same app opens a new stream (new sink-input) with 1000 Hz.
            world.SetState("pulseaudio", [new FakeInput(11, 0, "FakePlayer", appPid, 1000)]);
            await Task.Delay(1_200);

            // 3.4 s: the app exits -> after the exit grace the recording ends by itself.
            app.Kill(entireProcessTree: true);
            app.WaitForExit(2_000);
            world.SetState("pulseaudio", []);

            RecordingResult result = await completed.Task.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.True(result.Succeeded, result.Message);
            Assert.Contains("exited", result.Message, StringComparison.OrdinalIgnoreCase);
            string wav = Assert.Single(result.OutputPaths, p => p.EndsWith(".wav", StringComparison.OrdinalIgnoreCase));
            (_, float[] samples) = ReadResult(wav, result);
            double duration = samples.Length / 2.0 / 48_000;
            Assert.InRange(duration, 4.0, 7.0);

            float[] playing = Segment(samples, 0.15, 0.85);
            Assert.InRange(AmplitudeAt(playing, 440), 0.25, 0.55);
            Assert.True(AmplitudeAt(playing, 1000) < 0.05);

            float[] stopped = Segment(samples, 1.3, 2.0);
            Assert.True(Rms(stopped) < 0.01, $"Expected silence while the app was stopped, RMS was {Rms(stopped):F4}.");

            float[] secondStream = Segment(samples, 2.6, 3.3);
            Assert.InRange(AmplitudeAt(secondStream, 1000), 0.25, 0.55);
            Assert.True(AmplitudeAt(secondStream, 440) < 0.05);

            // The exit grace period is silence too, not a cut.
            float[] afterExit = Segment(samples, duration - 0.4, duration - 0.05);
            Assert.True(Rms(afterExit) < 0.01, $"Expected silence while waiting for exit, RMS was {Rms(afterExit):F4}.");

            Assert.Contains("--monitor-stream=10", world.ReadParecLog());
            Assert.Contains("--monitor-stream=11", world.ReadParecLog());
            Assert.DoesNotContain("load-module", world.ReadPactlLog());
        }
        finally
        {
            if (!app.HasExited)
                app.Kill(entireProcessTree: true);
            await engine.DisposeAsync();
        }
    }

    [Fact]
    public async Task DirectMonitor_IncludesStreamsOpenedAfterRecordingStarts()
    {
        using var world = new FakeWorld();
        world.SetState("pulseaudio", [new FakeInput(10, 0, "FakePlayer", Environment.ProcessId, 440)]);
        var backend = new LinuxAudioCaptureBackend(world.Pactl, world.Parec, world.StateHandlePath);
        var engine = new RecordingEngine(backend, new AudioConversionService());
        try
        {
            await engine.StartAsync(Request(world.SaveFolder, AppRequest("FakePlayer")));
            await Task.Delay(900);
            world.SetState("pulseaudio", [
                new FakeInput(10, 0, "FakePlayer", Environment.ProcessId, 440),
                new FakeInput(11, 0, "FakePlayer", Environment.ProcessId, 1000),
            ]);
            await Task.Delay(1_500);
            RecordingResult result = await engine.StopAsync();
            Assert.True(result.Succeeded, result.Message);
            string wav = Assert.Single(result.OutputPaths, p => p.EndsWith(".wav", StringComparison.OrdinalIgnoreCase));
            (_, float[] samples) = ReadResult(wav, result);
            double duration = samples.Length / 2.0 / 48_000;
            Assert.InRange(duration, 2.0, 4.0);

            float[] early = Segment(samples, 0.15, 0.6);
            Assert.InRange(AmplitudeAt(early, 440), 0.25, 0.55);
            Assert.True(AmplitudeAt(early, 1000) < 0.05);

            float[] late = Segment(samples, duration - 0.9, duration - 0.15);
            Assert.InRange(AmplitudeAt(late, 440), 0.25, 0.55);
            Assert.InRange(AmplitudeAt(late, 1000), 0.2, 0.55);

            Assert.Contains("--monitor-stream=11", world.ReadParecLog());
            Assert.DoesNotContain("load-module", world.ReadPactlLog());
        }
        finally
        {
            await engine.DisposeAsync();
        }
    }

    [Fact]
    public async Task LeftoverPrivateSinkModules_AreCleanedUpAtNextLaunch()
    {
        using var world = new FakeWorld();
        world.SetState("pulseaudio", [new FakeInput(20, 5, "FakePlayer", Environment.ProcessId, 440)], ["sar_capture_old"]);
        File.WriteAllLines(world.StateHandlePath, [
            "null_sink=sar_capture_old",
            "original_sink=sar_out",
            "null_module=41",
            "loopback_module=42",
        ]);

        var backend = new LinuxAudioCaptureBackend(world.Pactl, world.Parec, world.StateHandlePath);
        Assert.True(backend.Availability.IsSupported, backend.Availability.Reason);

        string log = world.ReadPactlLog();
        Assert.Contains("move-sink-input 20 sar_out", log);
        Assert.Contains("unload-module 42", log);
        Assert.Contains("unload-module 41", log);
        Assert.False(File.Exists(world.StateHandlePath));
    }

    [Fact]
    public async Task PipeWirePulse_UsesDirectMonitorStream_WhenProbeSucceeds()
    {
        using var world = new FakeWorld();
        world.SetState("PulseAudio (on PipeWire 1.6.2)", [new FakeInput(10, 0, "FakePlayer", Environment.ProcessId, 440)]);
        var backend = new LinuxAudioCaptureBackend(world.Pactl, world.Parec, world.StateHandlePath);
        var engine = new RecordingEngine(backend, new AudioConversionService());
        try
        {
            await engine.StartAsync(Request(world.SaveFolder, AppRequest("FakePlayer")));
            await Task.Delay(1_300);
            RecordingResult result = await engine.StopAsync();
            Assert.True(result.Succeeded, result.Message);
            string wav = Assert.Single(result.OutputPaths, p => p.EndsWith(".wav", StringComparison.OrdinalIgnoreCase));
            (_, float[] samples) = ReadResult(wav, result);
            Assert.InRange(AmplitudeAt(samples, 440), 0.25, 0.55);

            Assert.Contains("--monitor-stream=10", world.ReadParecLog());
            string pactlLog = world.ReadPactlLog();
            Assert.DoesNotContain("load-module", pactlLog);
            Assert.DoesNotContain("move-sink-input", pactlLog);
            Assert.False(File.Exists(world.StateHandlePath));
        }
        finally
        {
            await engine.DisposeAsync();
        }
    }

    [Fact]
    public async Task PipeWirePulse_FallsBackToPrivateNullSink_WhenProbeFails_AndCleansUpOnStop()
    {
        using var world = new FakeWorld();
        world.SetState("PulseAudio (on PipeWire 0.3.65)", [new FakeInput(10, 0, "FakePlayer", Environment.ProcessId, 440)], monitorStream: false);
        var backend = new LinuxAudioCaptureBackend(world.Pactl, world.Parec, world.StateHandlePath);
        var engine = new RecordingEngine(backend, new AudioConversionService());
        try
        {
            await engine.StartAsync(Request(world.SaveFolder, AppRequest("FakePlayer")));
            await Task.Delay(1_300);
            RecordingResult result = await engine.StopAsync();
            Assert.True(result.Succeeded, result.Message);
            string wav = Assert.Single(result.OutputPaths, p => p.EndsWith(".wav", StringComparison.OrdinalIgnoreCase));
            (_, float[] samples) = ReadResult(wav, result);
            Assert.InRange(AmplitudeAt(samples, 440), 0.25, 0.55);

            string parecLog = world.ReadParecLog();
            Assert.Contains("--device=sar_capture_", parecLog);
            // The only --monitor-stream call is the failed probe; recording itself uses the null sink.
            Assert.Single(parecLog.Split('\n'), line => line.Contains("--monitor-stream"));

            string pactlLog = world.ReadPactlLog();
            Assert.Contains("load-module module-null-sink", pactlLog);
            Assert.Contains("load-module module-loopback", pactlLog);
            Assert.Contains("move-sink-input 10 sar_capture_", pactlLog);
            Assert.Contains("unload-module 70", pactlLog);
            Assert.False(File.Exists(world.StateHandlePath));
        }
        finally
        {
            await engine.DisposeAsync();
        }
    }
}
