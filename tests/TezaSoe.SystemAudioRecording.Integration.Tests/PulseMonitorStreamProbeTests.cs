using TezaSoe.SystemAudioRecording.Audio.Linux;
using TezaSoe.SystemAudioRecording.Core.Audio;
using TezaSoe.SystemAudioRecording.Core.Models;
using Xunit;

namespace TezaSoe.SystemAudioRecording.Integration.Tests;

public class PulseMonitorStreamProbeTests
{
    private const string FakePactl = """
        #!/usr/bin/env python3
        import json, sys
        args = sys.argv[1:]
        if args == ["info"]:
            print("Server Name: PulseAudio (on PipeWire 1.6.2)")
            print("Default Sink: sar_out")
            print("Default Source: sar_mic")
            sys.exit(0)
        if len(args) >= 4 and args[0] == "-f" and args[1] == "json":
            if args[3] == "sink-inputs":
                print(json.dumps([{
                    "index": 10, "sink": 0, "corked": False,
                    "properties": {
                        "application.name": "FakePlayer",
                        "media.name": "Playback",
                        "application.process.binary": "fakeplayer",
                        "application.process.id": str(1),
                    },
                }]))
            elif args[3] == "sinks":
                print(json.dumps([{"index": 0, "name": "sar_out", "description": "Fake Speaker"}]))
            elif args[3] == "sources":
                print(json.dumps([{"index": 98, "name": "sar_out.monitor", "description": "Monitor", "monitor_of_sink": 0}]))
            sys.exit(0)
        if args[:1] == ["load-module"]:
            print("70")
            sys.exit(0)
        sys.exit(0)
        """;

    private const string SuccessfulParec = """
        #!/usr/bin/env python3
        import os, sys, time
        log = os.environ.get("SAR_PROBE_LOG")
        if log:
            with open(log, "a") as f:
                f.write(" ".join(sys.argv[1:]) + "\n")
        if any(a.startswith("--monitor-stream=") for a in sys.argv[1:]):
            sys.stdout.buffer.write(bytes(960 * 2 * 2))
            sys.stdout.buffer.flush()
            time.sleep(10)
            sys.exit(0)
        sys.exit(1)
        """;

    private const string FailingParec = """
        #!/usr/bin/env python3
        import os, sys
        log = os.environ.get("SAR_PROBE_LOG")
        if log:
            with open(log, "a") as f:
                f.write(" ".join(sys.argv[1:]) + "\n")
        if any(a.startswith("--monitor-stream=") for a in sys.argv[1:]):
            sys.stderr.write("Monitor streams are not supported by this server.\n")
            sys.exit(2)
        sys.exit(1)
        """;

    [Theory]
    [InlineData(true, typeof(PulseMonitorStreamSource))]
    [InlineData(false, typeof(LinuxApplicationSource))]
    public async Task RuntimeProbe_DecidesBetweenDirectMonitorAndNullSinkFallback(bool probeSucceeds, Type expectedSourceType)
    {
        string temp = Path.Combine(Path.GetTempPath(), "sar-probe-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(temp);
        string? oldLog = Environment.GetEnvironmentVariable("SAR_PROBE_LOG");
        try
        {
            string pactlPath = Path.Combine(temp, "pactl");
            string parecPath = Path.Combine(temp, "parec");
            string logPath = Path.Combine(temp, "parec.log");
            File.WriteAllText(pactlPath, FakePactl);
            File.WriteAllText(parecPath, probeSucceeds ? SuccessfulParec : FailingParec);
            if (!OperatingSystem.IsWindows())
            {
                File.SetUnixFileMode(pactlPath, UnixFileMode.UserExecute | UnixFileMode.UserRead | UnixFileMode.UserWrite);
                File.SetUnixFileMode(parecPath, UnixFileMode.UserExecute | UnixFileMode.UserRead | UnixFileMode.UserWrite);
            }
            Environment.SetEnvironmentVariable("SAR_PROBE_LOG", logPath);

            var backend = new LinuxAudioCaptureBackend(pactlPath, parecPath, Path.Combine(temp, "modules.state"));
            Assert.True(backend.Availability.IsSupported, backend.Availability.Reason);
            IAudioSource source = await backend.CreateApplicationSourceAsync(
                "pulse:FakePlayer",
                new AudioCaptureRequest("probe-test", "Probe Test"));
            try
            {
                Assert.IsType(expectedSourceType, source);
                string log = File.ReadAllText(logPath);
                Assert.Contains("--monitor-stream=10", log);
                Assert.Contains("--device=sar_out.monitor", log);
                Assert.Contains("--latency-msec=20", log);
            }
            finally
            {
                if (source is IDisposable disposable)
                    disposable.Dispose();
            }
        }
        finally
        {
            Environment.SetEnvironmentVariable("SAR_PROBE_LOG", oldLog);
            Directory.Delete(temp, recursive: true);
        }
    }
}
