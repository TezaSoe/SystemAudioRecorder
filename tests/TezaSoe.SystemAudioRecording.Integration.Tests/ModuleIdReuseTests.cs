using TezaSoe.SystemAudioRecording.Audio.Linux;
using Xunit;

namespace TezaSoe.SystemAudioRecording.Integration.Tests;

/// <summary>
/// After a reboot, saved module ids can belong to other modules. Cleanup must verify that a
/// module's arguments still reference our sar_capture sink name before unloading it.
/// </summary>
public class ModuleIdReuseTests
{
    private const string PactlOutput = """
Module #0
	Name: module-null-sink
	Argument: sink_name=auto_null.rate=48000
	Usage counter: 0
Module #7
	Name: module-alsa-sink
	Argument: device_id=0
	Usage counter: 1
Module #12
	Name: module-null-sink
	Argument: sink_name=sar_capture_1a2b3c4d5e6f rate=48000 channels=2
	Usage counter: 0
Module #19
	Name: module-loopback
	Argument: source=sar_capture_1a2b3c4d5e6f.monitor sink=alsa_output.pci-0000_00_1f.3 latency_msec=20
	Usage counter: 0
Module #23
	Name: module-loopback
	Argument: source=something_else.monitor sink=auto_null rate=44100
	Usage counter: 0
""";

    [Fact]
    public void ParseModuleArguments_FindsOwnSinkModule()
    {
        string? args = PulseClient.ParseModuleArguments(PactlOutput, 12);
        Assert.NotNull(args);
        Assert.Contains("sar_capture_1a2b3c4d5e6f", args);
    }

    [Fact]
    public void ParseModuleArguments_FindsOwnLoopbackModule()
    {
        string? args = PulseClient.ParseModuleArguments(PactlOutput, 19);
        Assert.NotNull(args);
        Assert.Contains("sar_capture_1a2b3c4d5e6f.monitor", args);
    }

    [Fact]
    public void ParseModuleArguments_ReusedIdOfForeignModuleReturnsItsArguments()
    {
        // Id 23 is a loopback of somebody else: its arguments do not contain our sink name,
        // so the cleanup guard must refuse to unload it.
        string? args = PulseClient.ParseModuleArguments(PactlOutput, 23);
        Assert.NotNull(args);
        Assert.DoesNotContain("sar_capture", args);
    }

    [Fact]
    public void ParseModuleArguments_UnknownIndexReturnsNull()
    {
        Assert.Null(PulseClient.ParseModuleArguments(PactlOutput, 99));
        Assert.Null(PulseClient.ParseModuleArguments("", 12));
    }

    [Fact]
    public void Cleanup_ReusedModuleIds_DoNotUnloadForeignModules()
    {
        // Saved ids 7 and 23 now belong to someone else's modules after a reboot: must not be unloaded.
        string log = RunCleanup("""
            Module #7
            	Name: module-null-sink
            	Argument: sink_name=auto_null rate=44100
            	Usage counter: 0
            Module #23
            	Name: module-loopback
            	Argument: source=someone.monitor sink=auto_null latency_msec=20
            	Usage counter: 0
            """, nullModule: 7, loopbackModule: 23);
        Assert.DoesNotContain("unload-module 7", log);
        Assert.DoesNotContain("unload-module 23", log);
    }

    [Fact]
    public void Cleanup_OwnModules_AreUnloadedAndForeignOneIsNot()
    {
        string log = RunCleanup("""
            Module #41
            	Name: module-null-sink
            	Argument: sink_name=sar_capture_old rate=48000 channels=2
            	Usage counter: 0
            Module #42
            	Name: module-loopback
            	Argument: source=someone.monitor sink=auto_null
            	Usage counter: 0
            """, nullModule: 41, loopbackModule: 42);
        Assert.Contains("unload-module 41", log);
        Assert.DoesNotContain("unload-module 42", log);
    }

    private static string RunCleanup(string listModulesOutput, int nullModule, int loopbackModule)
    {
        string dir = Path.Combine(Path.GetTempPath(), "sar_module_reuse", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            string logPath = Path.Combine(dir, "pactl.log");
            string modulesPath = Path.Combine(dir, "modules.txt");
            string statePath = Path.Combine(dir, "modules.state");
            File.WriteAllText(modulesPath, listModulesOutput);
            File.WriteAllLines(statePath, [
                "null_sink=sar_capture_old",
                "original_sink=sar_out",
                "null_module=" + nullModule,
                "loopback_module=" + loopbackModule,
            ]);
            string pactl = Path.Combine(dir, "pactl");
            File.WriteAllText(pactl, $"""
                #!/bin/sh
                echo "$@" >> '{logPath}'
                case "$1" in
                  info) printf 'Server Name: pulseaudio\nDefault Sink: sar_out\n' ;;
                  list) if [ "$2" = "modules" ]; then cat '{modulesPath}'; else printf ''; fi ;;
                  get-default-sink) printf 'sar_out\n' ;;
                esac
                exit 0
                """);
            if (!OperatingSystem.IsWindows())
                File.SetUnixFileMode(pactl, UnixFileMode.UserExecute | UnixFileMode.UserRead | UnixFileMode.UserWrite);

            _ = new LinuxAudioCaptureBackend(pactl, "/bin/false", statePath);
            Assert.False(File.Exists(statePath));
            return File.Exists(logPath) ? File.ReadAllText(logPath) : "";
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }
}
