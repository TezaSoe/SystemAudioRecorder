using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Serialization;
using TezaSoe.SystemAudioRecording.Audio.Linux;
using TezaSoe.SystemAudioRecording.Core;
using TezaSoe.SystemAudioRecording.Core.Audio;
using TezaSoe.SystemAudioRecording.Core.Conversion;
using TezaSoe.SystemAudioRecording.Core.Models;
using TezaSoe.SystemAudioRecording.Core.Recording;
using Xunit;
using RecordingSourceKind = TezaSoe.SystemAudioRecording.Core.Models.RecordingSourceKind;

namespace TezaSoe.SystemAudioRecording.Integration.Tests;

public class LinuxDeviceChangeTests
{
    [Fact]
    public async Task DefaultSinkSwitch_DuringWholeSystemRecording_ContinuesInOneFile()
    {
        using var world = new FakePulseWorld();
        world.Update(s =>
        {
            s.Sinks =
            [
                new FakeSink { Index = 0, Name = "sink_a", Description = "Assert A", ActivePort = "analog-output-speaker", Freq = 440 },
                new FakeSink { Index = 1, Name = "sink_b", Description = "Assert B", ActivePort = "analog-output-headphones", Freq = 1000 },
            ];
        });
        var messages = new List<RecordingMessage>();
        (RecordingResult result, float[][] tracks) = await RecordAsync(world,
            new RecordingSourceRequest(RecordingSourceKind.System),
            async engine =>
            {
                engine.Message += m => messages.Add(m);
                await Task.Delay(1300);
                world.Update(s => s.DefaultSink = "sink_b");
                world.AppendEvent("Event 'change' on server #0");
                await Task.Delay(1600);
            });

        Assert.True(result.Succeeded, result.Message);
        float[] mono = tracks[0];
        double duration = mono.Length / 2 / 48000.0;
        Assert.InRange(duration, 2.7, 3.6);
        Assert.True(AmplitudeAt(Segment(mono, 0.3, 1.1), 440) > 0.15,
            $"Missing 440 Hz before the switch: len={mono.Length} amp440={AmplitudeAt(Segment(mono, 0.3, 1.1), 440):F4} amp220={AmplitudeAt(Segment(mono, 0.3, 1.1), 220):F4} amp880={AmplitudeAt(Segment(mono, 0.3, 1.1), 880):F4} amp1000={AmplitudeAt(Segment(mono, 0.3, 1.1), 1000):F4} rms={Rms(Segment(mono, 0.3, 1.1)):F4} files={tracks.Length} parec={string.Join(";", world.ParecLogLines())}");
        Assert.True(AmplitudeAt(Segment(mono, 1.3, 1.9), 440) > 0.05, "440 Hz should still be present until the switch completes.");
        Assert.True(AmplitudeAt(Segment(mono, 2.1, 2.9), 1000) > 0.15, "Missing 1000 Hz after the switch.");
        Assert.True(AmplitudeAt(Segment(mono, 2.1, 2.9), 440) < 0.05, "Old sink tone continued after the switch.");
        Assert.Contains(messages, m => m.Kind == FaultKind.DeviceChanged && m.IsWarning && !m.IsRecovery);
        Assert.Contains(messages, m => m.Kind == FaultKind.DeviceChanged && m.IsRecovery);
    }

    [Fact]
    public async Task RecordedSinkRemoved_AnotherBecomesDefault_RecordingContinues()
    {
        using var world = new FakePulseWorld();
        world.Update(s =>
        {
            s.Sinks =
            [
                new FakeSink { Index = 0, Name = "sink_a", Description = "Assert A", Freq = 440 },
                new FakeSink { Index = 1, Name = "sink_b", Description = "Assert B", Freq = 1000 },
            ];
        });
        var messages = new List<RecordingMessage>();
        (RecordingResult result, float[][] tracks) = await RecordAsync(world,
            new RecordingSourceRequest(RecordingSourceKind.System),
            async engine =>
            {
                engine.Message += m => messages.Add(m);
                await Task.Delay(1200);
                world.Update(s =>
                {
                    s.Sinks.RemoveAll(x => x.Name == "sink_a");
                    s.DefaultSink = "sink_b";
                });
                world.AppendEvent("Event 'remove' on sink #0");
                await Task.Delay(1600);
            });

        Assert.True(result.Succeeded, result.Message);
        float[] mono = tracks[0];
        Assert.InRange(mono.Length / 2 / 48000.0, 2.5, 3.5);
        Assert.True(AmplitudeAt(Segment(mono, 0.3, 1.0), 440) > 0.15);
        Assert.True(AmplitudeAt(Segment(mono, 2.0, 2.6), 1000) > 0.15);
        Assert.Contains(messages, m => m.Kind == FaultKind.DeviceChanged && m.IsRecovery);
    }

    [Fact]
    public async Task AllSinksRemovedThenBack_SilenceInBetweenAndRightLength()
    {
        using var world = new FakePulseWorld();
        world.Update(s =>
        {
            s.Sinks = [new FakeSink { Index = 0, Name = "sink_a", Description = "Assert A", Freq = 440 }];
        });
        (RecordingResult result, float[][] tracks) = await RecordAsync(world,
            new RecordingSourceRequest(RecordingSourceKind.System),
            async engine =>
            {
                await Task.Delay(1000);
                world.Update(s =>
                {
                    s.Sinks.Clear();
                    s.DefaultSink = null;
                });
                world.AppendEvent("Event 'remove' on sink #0");
                await Task.Delay(1100);
                world.Update(s =>
                {
                    s.Sinks = [new FakeSink { Index = 1, Name = "sink_b", Description = "Assert B", Freq = 1000 }];
                    s.DefaultSink = "sink_b";
                });
                world.AppendEvent("Event 'new' on sink #1");
                await Task.Delay(1300);
            });

        Assert.True(result.Succeeded, result.Message);
        float[] mono = tracks[0];
        Assert.InRange(mono.Length / 2 / 48000.0, 2.7, 4.0);
        Assert.True(AmplitudeAt(Segment(mono, 0.2, 0.8), 440) > 0.15);
        float[] gap = Segment(mono, 1.4, 1.8);
        Assert.True(Rms(gap) < 0.005, $"Expected silence with no sinks, RMS was {Rms(gap):F4}.");
        Assert.True(AmplitudeAt(Segment(mono, 2.4, 3.1), 1000) > 0.15);
    }

    [Fact]
    public async Task SystemAndMicrophone_SinkSwitch_PulseAfterSwitchAlignedWithin50ms()
    {
        using var world = new FakePulseWorld();
        world.Update(s =>
        {
            s.Sinks =
            [
                new FakeSink { Index = 0, Name = "sink_a", Description = "Assert A", Freq = 440 },
                new FakeSink { Index = 1, Name = "sink_b", Description = "Assert B", Freq = 0 },
            ];
            s.Sources = [new FakeSource { Index = 3, Name = "mic_a", Description = "Mic A", Freq = 0 }];
        });
        double pulseStart = 0;
        (RecordingResult result, float[][] tracks) = await RecordAsync(world,
            [new RecordingSourceRequest(RecordingSourceKind.System), new RecordingSourceRequest(RecordingSourceKind.Microphone)],
            async engine =>
            {
                await Task.Delay(1200);
                world.Update(s =>
                {
                    s.DefaultSink = "sink_b";
                    s.PulseStart = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() / 1000.0 + 0.5;
                    s.PulseEnd = s.PulseStart + 0.25;
                    pulseStart = s.PulseStart.Value;
                });
                world.AppendEvent("Event 'change' on server #0");
                await Task.Delay(1500);
                _ = pulseStart;
            }, OutputMode.Separate);

        Assert.True(result.Succeeded, result.Message);
        Assert.Equal(2, tracks.Length);
        float[] systemTrack = tracks.Single(t => AmplitudeAt(Segment(t, 0.2, 0.9), 440) > 0.15);
        float[] micTrack = tracks.Single(t => !ReferenceEquals(t, systemTrack));
        double systemPulse = PulseOnsetSeconds(systemTrack, 1000);
        double micPulse = PulseOnsetSeconds(micTrack, 1000);
        Assert.True(systemPulse >= 0, "No pulse in the system track.");
        Assert.True(micPulse >= 0, "No pulse in the microphone track.");
        double offset = Math.Abs(systemPulse - micPulse);
        Assert.True(offset <= 0.05,
            $"Pulse misaligned between tracks: system={systemPulse:F4}s mic={micPulse:F4}s offset={offset * 1000:F2}ms.");
    }

    [Fact]
    public async Task Microphone_DefaultSourceChanges_RunningMicrophoneStaysInUse()
    {
        using var world = new FakePulseWorld();
        world.Update(s =>
        {
            s.Sources =
            [
                new FakeSource { Index = 3, Name = "mic_a", Description = "Mic A", Freq = 880 },
                new FakeSource { Index = 4, Name = "mic_b", Description = "Mic B", Freq = 440 },
            ];
            s.DefaultSource = "mic_a";
        });
        (RecordingResult result, float[][] tracks) = await RecordAsync(world,
            new RecordingSourceRequest(RecordingSourceKind.Microphone),
            async engine =>
            {
                await Task.Delay(1000);
                world.Update(s => s.DefaultSource = "mic_b");
                world.AppendEvent("Event 'change' on server #0");
                await Task.Delay(1200);
            });

        Assert.True(result.Succeeded, result.Message);
        Assert.Contains(world.ParecLogLines(), l => l.Contains("--device=mic_a", StringComparison.Ordinal));
        Assert.DoesNotContain(world.ParecLogLines(), l => l.Contains("--device=mic_b", StringComparison.Ordinal));
        float[] mono = tracks[0];
        Assert.True(AmplitudeAt(Segment(mono, 1.5, 2.1), 880) > 0.15);
        Assert.True(AmplitudeAt(Segment(mono, 1.5, 2.1), 440) < 0.05);
    }

    [Fact]
    public async Task Microphone_Removed_FallsBackToDefault_AndReturnsToOriginal()
    {
        using var world = new FakePulseWorld();
        world.Update(s =>
        {
            s.Sources =
            [
                new FakeSource { Index = 3, Name = "mic_a", Description = "Mic A", Freq = 880 },
                new FakeSource { Index = 4, Name = "mic_b", Description = "Mic B", Freq = 440 },
            ];
            s.DefaultSource = "mic_a";
        });
        var backend = new LinuxAudioCaptureBackend(world.PactlPath, world.ParecPath, world.CaptureStatePath);
        var sink = new TestAudioSink();
        IAudioSource source = await backend.CreateMicrophoneSourceAsync(null, new AudioCaptureRequest("test", "test"));
        var faults = new List<SourceFault>();
        source.Faulted += f => faults.Add(f);
        source.Start(sink);
        try
        {
            Assert.Equal("Mic A", source.CurrentDeviceName);
            world.Update(s =>
            {
                s.Sources.RemoveAll(x => x.Name == "mic_a");
                s.DefaultSource = "mic_b";
            });
            world.AppendEvent("Event 'remove' on source #3");
            await WaitUntilAsync(() => source.CurrentDeviceName == "Mic B", 5);
            world.Update(s =>
            {
                s.Sources.Insert(0, new FakeSource { Index = 3, Name = "mic_a", Description = "Mic A", Freq = 880 });
                s.DefaultSource = "mic_a";
            });
            world.AppendEvent("Event 'new' on source #3");
            await WaitUntilAsync(() => source.CurrentDeviceName == "Mic A", 5);

            Assert.Contains(world.ParecLogLines(), l => l.Contains("--device=mic_b", StringComparison.Ordinal));
            Assert.DoesNotContain(world.ParecLogLines(), l => l.Contains(".monitor", StringComparison.Ordinal));
            Assert.Contains(faults, f => f.Kind == FaultKind.DeviceChanged && !f.IsTerminal && !f.IsRecovery);
            Assert.Contains(faults, f => f.Kind == FaultKind.DeviceChanged && !f.IsTerminal && f.IsRecovery);
        }
        finally
        {
            source.Stop();
            source.Dispose();
            await Task.Delay(200);
        }
    }

    [Fact]
    public async Task OneApp_MonitorStreamPath_StreamMovesToAnotherSink_ToneContinuesWithoutOtherApp()
    {
        using var world = new FakePulseWorld();
        world.Update(s =>
        {
            s.Sinks =
            [
                new FakeSink { Index = 0, Name = "sink_a", Description = "Assert A", Freq = 0 },
                new FakeSink { Index = 1, Name = "sink_b", Description = "Assert B", Freq = 0 },
            ];
            s.Inputs =
            [
                new FakeInput { Index = 20, Sink = 0, App = "AppA", Pid = Environment.ProcessId, Freq = 440 },
                new FakeInput { Index = 21, Sink = 1, App = "AppB", Pid = Environment.ProcessId + 1, Freq = 300 },
            ];
        });
        (RecordingResult result, float[][] tracks) = await RecordAsync(world,
            new RecordingSourceRequest(RecordingSourceKind.Application, "pulse:AppA", "AppA"),
            async engine =>
            {
                await Task.Delay(1200);
                world.Update(s => s.Inputs.Single(i => i.App == "AppA").Sink = 1);
                world.AppendEvent("Event 'change' on sink-input #20");
                await Task.Delay(1600);
            });

        Assert.True(result.Succeeded, result.Message);
        float[] mono = tracks[0];
        Assert.True(AmplitudeAt(Segment(mono, 0.3, 1.0), 440) > 0.15, "Missing app tone before move.");
        Assert.True(AmplitudeAt(Segment(mono, 2.0, 2.7), 440) > 0.15, "App tone stopped after its stream moved.");
        Assert.True(AmplitudeAt(mono, 300) < 0.03, "Another app's tone leaked into monitor-stream capture.");
        Assert.DoesNotContain(world.PactlLogLines(), l => l.Contains("move-sink-input", StringComparison.Ordinal));
    }

    [Fact]
    public async Task OneApp_FallbackPath_StreamMovesToAnotherSink_ToneContinuesAndLoopbackKept()
    {
        using var world = new FakePulseWorld();
        world.Update(s =>
        {
            s.ProbeSupport = false;
            s.Sinks =
            [
                new FakeSink { Index = 0, Name = "sink_a", Description = "Assert A", Freq = 0 },
                new FakeSink { Index = 1, Name = "sink_b", Description = "Assert B", Freq = 0 },
            ];
            s.Inputs =
            [
                new FakeInput { Index = 20, Sink = 0, App = "AppA", Pid = Environment.ProcessId, Freq = 440 },
                new FakeInput { Index = 21, Sink = 1, App = "AppB", Pid = Environment.ProcessId + 1, Freq = 300 },
            ];
        });
        (RecordingResult result, float[][] tracks) = await RecordAsync(world,
            new RecordingSourceRequest(RecordingSourceKind.Application, "pulse:AppA", "AppA"),
            async engine =>
            {
                await Task.Delay(1400);
                world.Update(s => s.Inputs.Single(i => i.App == "AppA").Sink = 1);
                world.AppendEvent("Event 'change' on sink-input #20");
                await Task.Delay(1700);
            });

        Assert.True(result.Succeeded, result.Message);
        float[] mono = tracks[0];
        Assert.True(AmplitudeAt(Segment(mono, 0.5, 1.2), 440) > 0.15, "Missing app tone before move.");
        Assert.True(AmplitudeAt(Segment(mono, 2.2, 2.9), 440) > 0.15, "App tone stopped after its stream moved.");
        Assert.True(AmplitudeAt(mono, 300) < 0.03, "Another app's tone leaked into single-app capture.");
        string[] log = world.PactlLogLines();
        string? nullSink = world.ReadState().Sinks.FirstOrDefault(x => x.Name.StartsWith("sar_capture_", StringComparison.Ordinal))?.Name;
        Assert.NotNull(nullSink);
        Assert.True(log.Count(l => l.Contains($"move-sink-input 20 {nullSink}", StringComparison.Ordinal)) >= 2);
        Assert.Contains(log, l => l.Contains("module-loopback", StringComparison.Ordinal) && l.Contains("sink=sink_a", StringComparison.Ordinal));
        Assert.Equal("sink_a", world.ReadState().Sinks.Single(x => x.Index == world.ReadState().Inputs.Single(i => i.App == "AppA").Sink).Name);
    }

    [Fact]
    public async Task DevicesChanged_RaisedForRelevantChanges_DebouncedForVolume_AndRestartsSubscriber()
    {
        using var world = new FakePulseWorld();
        world.Update(s =>
        {
            s.Sinks =
            [
                new FakeSink { Index = 0, Name = "sink_a", Description = "Assert A", ActivePort = "analog-output-speaker" },
                new FakeSink { Index = 1, Name = "sink_b", Description = "Assert B", ActivePort = "analog-output-speaker" },
            ];
            s.Sources = [new FakeSource { Index = 3, Name = "mic_a", Description = "Mic A" }];
        });
        var backend = new LinuxAudioCaptureBackend(world.PactlPath, world.ParecPath, world.CaptureStatePath);
        int count = 0;
        Action handler = () => Interlocked.Increment(ref count);
        IDeviceChangeNotifier notifier = Assert.IsAssignableFrom<IDeviceChangeNotifier>(backend);
        notifier.DevicesChanged += handler;
        try
        {
            await WaitUntilAsync(() => world.SubscribePids().Length >= 1, 5);

            // Active port changes on the same default sink.
            world.Update(s => s.Sinks.Single(x => x.Name == "sink_a").ActivePort = "analog-output-headphones");
            world.AppendEvent("Event 'change' on sink #0");
            await WaitUntilAsync(() => Volatile.Read(ref count) >= 1, 5);

            // New default sink.
            world.Update(s => s.DefaultSink = "sink_b");
            world.AppendEvent("Event 'change' on server #0");
            await WaitUntilAsync(() => Volatile.Read(ref count) >= 2, 5);

            // Added device.
            world.Update(s => s.Sinks.Add(new FakeSink { Index = 2, Name = "sink_c", Description = "Assert C" }));
            world.AppendEvent("Event 'new' on sink #2");
            await WaitUntilAsync(() => Volatile.Read(ref count) >= 3, 5);

            // Removed device.
            world.Update(s => s.Sinks.RemoveAll(x => x.Name == "sink_c"));
            world.AppendEvent("Event 'remove' on sink #2");
            await WaitUntilAsync(() => Volatile.Read(ref count) >= 4, 5);

            // Volume changes must not raise and must not cause a flood of pactl calls.
            int countAfterDevices = Volatile.Read(ref count);
            int logBefore = world.PactlLogLines().Length;
            for (int i = 0; i < 30; i++)
            {
                int v = i;
                world.Update(s => s.Sinks.Single(x => x.Name == "sink_a").Volume = v);
                world.AppendEvent("Event 'change' on sink #0");
                await Task.Delay(15);
            }
            await Task.Delay(800);
            Assert.Equal(countAfterDevices, Volatile.Read(ref count));
            int calls = world.PactlLogLines().Length - logBefore;
            Assert.True(calls <= 15, $"Many volume changes caused {calls} pactl calls.");

            // Killed subscriber is restarted and reports again.
            int pid = world.SubscribePids()[^1];
            Process.GetProcessById(pid).Kill(entireProcessTree: true);
            await WaitUntilAsync(() => world.SubscribePids().Length > 1 && world.SubscribePids()[^1] != pid, 7);
            world.Update(s => s.Sinks.Single(x => x.Name == "sink_b").ActivePort = "analog-output-hdmi");
            world.AppendEvent("Event 'change' on sink #1");
            await WaitUntilAsync(() => Volatile.Read(ref count) >= countAfterDevices + 1, 7);
        }
        finally
        {
            notifier.DevicesChanged -= handler;
            backend.Dispose();
            await Task.Delay(200);
        }
        foreach (int pid in world.SubscribePids())
            Assert.False(IsProcessAlive(pid), $"Subscribe process {pid} survived Dispose.");
    }

    [Fact]
    public async Task StopDuringReopening_ReturnsWithinTwoSeconds_AndLeavesNoChildProcess()
    {
        using var world = new FakePulseWorld();
        world.Update(s =>
        {
            s.Sinks = [new FakeSink { Index = 0, Name = "sink_a", Description = "Assert A", Freq = 440 }];
        });
        var backend = new LinuxAudioCaptureBackend(world.PactlPath, world.ParecPath, world.CaptureStatePath);
        Assert.True(backend.Availability.IsSupported, backend.Availability.Reason);
        var sink = new TestAudioSink();
        IAudioSource source = await backend.CreateSystemSourceAsync(new AudioCaptureRequest("test", "test"));
        source.Start(sink);
        try
        {
            await Task.Delay(500);
            world.Update(s =>
            {
                s.Sinks.Clear();
                s.DefaultSink = null;
            });
            world.AppendEvent("Event 'remove' on sink #0");
            await Task.Delay(400);
            var sw = Stopwatch.StartNew();
            source.Stop();
            sw.Stop();
            Assert.True(sw.Elapsed < TimeSpan.FromSeconds(2), $"Stop took {sw.Elapsed.TotalSeconds:F2}s during reopening.");
        }
        finally
        {
            source.Dispose();
            backend.Dispose();
        }
        await Task.Delay(250);
        foreach (int pid in world.AllParecPids().Concat(world.SubscribePids()))
            Assert.False(IsProcessAlive(pid), $"Child process {pid} survived Stop/Dispose.");
    }

    private static async Task<(RecordingResult Result, float[][] Tracks)> RecordAsync(
        FakePulseWorld world,
        RecordingSourceRequest source,
        Func<RecordingEngine, Task> duringRecording,
        OutputMode mode = OutputMode.Mixed,
        Action<RecordingEngine>? beforeStart = null)
        => await RecordAsync(world, [source], duringRecording, mode, beforeStart);

    private static async Task<(RecordingResult Result, float[][] Tracks)> RecordAsync(
        FakePulseWorld world,
        RecordingSourceRequest[] sources,
        Func<RecordingEngine, Task> duringRecording,
        OutputMode mode = OutputMode.Mixed,
        Action<RecordingEngine>? beforeStart = null)
    {
        string saveFolder = world.SaveFolder;
        var backend = new LinuxAudioCaptureBackend(world.PactlPath, world.ParecPath, world.CaptureStatePath);
        Assert.True(backend.Availability.IsSupported, backend.Availability.Reason);
        await using var engine = new RecordingEngine(backend, new AudioConversionService());
        beforeStart?.Invoke(engine);
        var request = new RecordingRequest(saveFolder, mode, RecordingFormat.Wav, 192, 96, sources);
        await engine.StartAsync(request);
        try
        {
            await Task.Delay(300);
            await duringRecording(engine);
            RecordingResult result = await engine.StopAsync();
            string[] files = result.OutputPaths.Where(p => p.EndsWith(".wav", StringComparison.OrdinalIgnoreCase)).ToArray();
            float[][] tracks = files.Select(ReadWav).ToArray();
            return (result, tracks);
        }
        finally
        {
            await engine.DisposeAsync();
        }
    }

    private static float[] ReadWav(string path)
    {
        using IAudioDecoder decoder = AudioCodecFactory.OpenDecoder(path);
        var list = new List<float>();
        var buffer = new float[48_000 * 2];
        while (true)
        {
            int frames = decoder.Read(buffer, buffer.Length / 2);
            if (frames <= 0)
                break;
            list.AddRange(buffer.AsSpan(0, frames * 2).ToArray());
        }
        return [.. list];
    }

    private static float[] Segment(float[] stereo, double startSeconds, double endSeconds)
    {
        int totalFrames = stereo.Length / 2;
        int start = Math.Clamp((int)(startSeconds * 48_000), 0, totalFrames);
        int end = Math.Clamp((int)(endSeconds * 48_000), start, totalFrames);
        float[] result = new float[(end - start) * 2];
        Array.Copy(stereo, start * 2, result, 0, result.Length);
        return result;
    }

    private static double UnixNow() => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() / 1000.0;

    [Fact]
    public async Task FailedSinkListQuery_DoesNotStopRunningCapture_AndLengthMatchesRecordingClock()
    {
        using var world = new FakePulseWorld();
        world.Update(s =>
        {
            s.Sinks =
            [
                new FakeSink { Index = 0, Name = "sink_a", Description = "Assert A", ActivePort = "analog-output-speaker", Freq = 440 },
                new FakeSink { Index = 1, Name = "sink_b", Description = "Assert B", ActivePort = "analog-output-speaker", Freq = 1000 },
            ];
        });
        var messages = new List<RecordingMessage>();
        double clockSeconds = 0;
        var sw = new Stopwatch();
        (RecordingResult result, float[][] tracks) = await RecordAsync(world,
            new RecordingSourceRequest(RecordingSourceKind.System),
            async engine =>
            {
                engine.Message += m => messages.Add(m);
                sw.Start();
                await Task.Delay(900);
                world.Update(s =>
                {
                    s.DefaultSink = "sink_b";
                    s.FailUntil["list sinks"] = UnixNow() + 1.0;
                });
                world.AppendEvent("Event 'change' on server #0");
                await Task.Delay(4200);
                clockSeconds = 0.3 + sw.Elapsed.TotalSeconds;
            });

        Assert.True(result.Succeeded, result.Message);
        float[] mono = tracks[0];
        double duration = mono.Length / 2 / 48000.0;
        Assert.InRange(duration, clockSeconds - 0.3, clockSeconds + 0.3);
        Assert.DoesNotContain(messages, m => m.Text.Contains("No audio output device", StringComparison.Ordinal));
        Assert.True(AmplitudeAt(Segment(mono, 1.7, 2.6), 440) > 0.15,
            "Capture stopped or lost audio while pactl list sinks was failing.");
        Assert.True(AmplitudeAt(Segment(mono, 4.3, 5.2), 1000) > 0.15,
            "Did not switch to the new default sink once list sinks recovered.");
    }

    [Fact]
    public async Task FailedSourceListQuery_DoesNotStopRunningMicrophoneCapture()
    {
        using var world = new FakePulseWorld();
        world.Update(s =>
        {
            s.Sources = [new FakeSource { Index = 3, Name = "mic_a", Description = "Mic A", Freq = 880 }];
            s.DefaultSource = "mic_a";
        });
        var messages = new List<RecordingMessage>();
        (RecordingResult result, float[][] tracks) = await RecordAsync(world,
            new RecordingSourceRequest(RecordingSourceKind.Microphone),
            async engine =>
            {
                engine.Message += m => messages.Add(m);
                await Task.Delay(900);
                world.Update(s => s.FailUntil["list sources"] = UnixNow() + 1.5);
                world.AppendEvent("Event 'change' on server #0");
                await Task.Delay(2100);
            });

        Assert.True(result.Succeeded, result.Message);
        Assert.DoesNotContain(messages, m => m.Text.Contains("No microphone is available", StringComparison.Ordinal));
        Assert.DoesNotContain(messages, m => m.IsWarning);
        float[] mono = tracks[0];
        Assert.True(AmplitudeAt(Segment(mono, 1.6, 2.8), 880) > 0.15,
            "Microphone capture stopped or lost audio while pactl list sources was failing.");
    }

    [Fact]
    public async Task ServerUnavailableWhileAudioKeepsArriving_DoesNotEndRecordingAfterTenSeconds()
    {
        using var world = new FakePulseWorld();
        world.Update(s =>
        {
            s.Sinks = [new FakeSink { Index = 0, Name = "sink_a", Description = "Assert A", Freq = 440 }];
        });
        var messages = new List<RecordingMessage>();
        double clockSeconds = 0;
        var sw = new Stopwatch();
        (RecordingResult result, float[][] tracks) = await RecordAsync(world,
            new RecordingSourceRequest(RecordingSourceKind.System),
            async engine =>
            {
                engine.Message += m => messages.Add(m);
                sw.Start();
                await Task.Delay(800);
                world.Update(s => s.FailUntil["info"] = UnixNow() + 13.0);
                world.AppendEvent("Event 'change' on server #0");
                await Task.Delay(12500);
                clockSeconds = 0.3 + sw.Elapsed.TotalSeconds;
            });

        Assert.True(result.Succeeded, result.Message);
        Assert.DoesNotContain(messages, m => m.Text.Contains("stopped responding", StringComparison.Ordinal));
        float[] mono = tracks[0];
        double duration = mono.Length / 2 / 48000.0;
        Assert.InRange(duration, clockSeconds - 0.3, clockSeconds + 0.3);
        Assert.True(AmplitudeAt(Segment(mono, 11.0, 12.0), 440) > 0.15,
            "Audio that kept arriving was not recorded while pactl did not answer.");
    }

    [Fact]
    public async Task FailingParec_BacksOff_ReportsLostOnce_StaysSilent_AndNeverClaimsRecovery()
    {
        using var world = new FakePulseWorld();
        world.Update(s =>
        {
            s.ParecFail = true;
            s.Sinks = [new FakeSink { Index = 0, Name = "sink_a", Description = "Assert A", Freq = 440 }];
        });
        var messages = new List<RecordingMessage>();
        var sw = new Stopwatch();
        bool recoveryWhileFailing = false;
        (RecordingResult result, float[][] tracks) = await RecordAsync(world,
            new RecordingSourceRequest(RecordingSourceKind.System),
            async engine =>
            {
                await Task.Delay(9000);
                recoveryWhileFailing = messages.Any(m => m.IsRecovery);
                await Task.Delay(1200);
            },
            beforeStart: engine =>
            {
                engine.Message += m => messages.Add(m);
                engine.StateChanged += state =>
                {
                    if (state == RecordingState.Recording)
                        sw.Restart();
                    else if (state == RecordingState.Stopping)
                        sw.Stop();
                };
            });
        double clockSeconds = sw.Elapsed.TotalSeconds;

        Assert.True(result.Succeeded, result.Message);
        Assert.False(recoveryWhileFailing, "Recovery was reported before any audio had arrived.");
        Assert.Equal(1, messages.Count(m => m.Kind == FaultKind.DeviceChanged && m.IsWarning && !m.IsRecovery));
        Assert.Equal(0, messages.Count(m => m.IsRecovery));
        float[] mono = tracks[0];
        Assert.True(Rms(mono) < 0.01, $"Expected silence while parec keeps failing, RMS was {Rms(mono):F4}.");
        double duration = mono.Length / 2 / 48000.0;
        Assert.InRange(duration, clockSeconds - 0.3, clockSeconds + 0.3);
        int starts = world.ParecLogLines().Length;
        Assert.True(starts <= 12, $"{starts} parec starts in 10 s: restarts are not backing off.");
    }

    [Fact]
    public async Task FailingParec_RecoveryReportedOnlyAfterAudioArrives()
    {
        using var world = new FakePulseWorld();
        world.Update(s =>
        {
            s.ParecFail = true;
            s.Sinks = [new FakeSink { Index = 0, Name = "sink_a", Description = "Assert A", Freq = 440 }];
        });
        var messages = new List<RecordingMessage>();
        bool recovered = false;
        (RecordingResult result, float[][] tracks) = await RecordAsync(world,
            new RecordingSourceRequest(RecordingSourceKind.System),
            async engine =>
            {
                await Task.Delay(1500);
                Assert.DoesNotContain(messages, m => m.IsRecovery);
                world.Update(s => s.ParecFail = false);
                await WaitUntilAsync(() => messages.Any(m => m.IsRecovery), 8);
                await Task.Delay(800);
                recovered = true;
            },
            beforeStart: engine => engine.Message += m => messages.Add(m));

        Assert.True(recovered);
        Assert.True(result.Succeeded, result.Message);
        Assert.Equal(1, messages.Count(m => m.IsRecovery));
        Assert.Equal(1, messages.Count(m => m.Kind == FaultKind.DeviceChanged && m.IsWarning && !m.IsRecovery));
        float[] mono = tracks[0];
        double duration = mono.Length / 2 / 48000.0;
        Assert.True(AmplitudeAt(Segment(mono, duration - 0.7, duration - 0.1), 440) > 0.15,
            "Audio did not arrive after parec started working again.");
    }

    [Fact]
    public async Task UndisturbedRecordingWithBothSources_StartsAtMost25PactlProcessesInTenSeconds()
    {
        using var world = new FakePulseWorld();
        world.Update(s =>
        {
            s.Sinks = [new FakeSink { Index = 0, Name = "sink_a", Description = "Assert A", Freq = 440 }];
            s.Sources = [new FakeSource { Index = 3, Name = "mic_a", Description = "Mic A", Freq = 880 }];
            s.DefaultSource = "mic_a";
        });
        var backend = new LinuxAudioCaptureBackend(world.PactlPath, world.ParecPath, world.CaptureStatePath);
        Assert.True(backend.Availability.IsSupported, backend.Availability.Reason);
        await using var engine = new RecordingEngine(backend, new AudioConversionService());
        RecordingSourceRequest[] sources =
        [
            new RecordingSourceRequest(RecordingSourceKind.System),
            new RecordingSourceRequest(RecordingSourceKind.Microphone),
        ];
        var request = new RecordingRequest(world.SaveFolder, OutputMode.Mixed, RecordingFormat.Wav, 192, 96, sources);
        await engine.StartAsync(request);
        int before = world.PactlLogLines().Length;
        await Task.Delay(10_000);
        int after = world.PactlLogLines().Length;
        RecordingResult result = await engine.StopAsync();
        Assert.True(result.Succeeded, result.Message);
        int starts = after - before;
        Assert.True(starts <= 25, $"{starts} pactl starts in 10 s of undisturbed recording with both sources.");
        Assert.True(starts >= 8, $"Only {starts} pactl starts in 10 s: the sources are not checking devices.");
    }

    [Fact]
    public async Task VolumeChangesWithBothSources_KeepPactlStartsLow_AndFollowSinkSwitchWithinOneSecond()
    {
        using var world = new FakePulseWorld();
        world.Update(s =>
        {
            s.Sinks =
            [
                new FakeSink { Index = 0, Name = "sink_a", Description = "Assert A", Freq = 440 },
                new FakeSink { Index = 1, Name = "sink_b", Description = "Assert B", Freq = 1000 },
            ];
            s.Sources = [new FakeSource { Index = 3, Name = "mic_a", Description = "Mic A", Freq = 880 }];
            s.DefaultSource = "mic_a";
        });
        var backend = new LinuxAudioCaptureBackend(world.PactlPath, world.ParecPath, world.CaptureStatePath);
        Assert.True(backend.Availability.IsSupported, backend.Availability.Reason);
        await using var engine = new RecordingEngine(backend, new AudioConversionService());
        RecordingSourceRequest[] sources =
        [
            new RecordingSourceRequest(RecordingSourceKind.System),
            new RecordingSourceRequest(RecordingSourceKind.Microphone),
        ];
        var request = new RecordingRequest(world.SaveFolder, OutputMode.Mixed, RecordingFormat.Wav, 192, 96, sources);
        await engine.StartAsync(request);
        {
            int before = world.PactlLogLines().Length;
            long startedTicks = Stopwatch.GetTimestamp();
            int sinkBStarts = world.ParecLogLines().Count(l => l.Contains("sink_b.monitor", StringComparison.Ordinal));
            long switchTicks = 0;
            long followedTicks = 0;
            for (int i = 0; i < 120; i++)
            {
                int volume = i;
                world.Update(s => s.Sinks.Single(x => x.Name == "sink_a").Volume = volume);
                world.AppendEvent("Event 'change' on sink #0");
                if (i == 60)
                {
                    switchTicks = Stopwatch.GetTimestamp();
                    world.Update(s => s.DefaultSink = "sink_b");
                    world.AppendEvent("Event 'change' on server #0");
                }
                if (switchTicks != 0 && followedTicks == 0
                    && world.ParecLogLines().Count(l => l.Contains("sink_b.monitor", StringComparison.Ordinal)) > sinkBStarts)
                    followedTicks = Stopwatch.GetTimestamp();
                await Task.Delay(40);
            }
            double remaining = 10.0 - Stopwatch.GetElapsedTime(startedTicks).TotalSeconds;
            if (remaining > 0)
                await Task.Delay(TimeSpan.FromSeconds(remaining));
            int after = world.PactlLogLines().Length;
            if (followedTicks == 0)
                throw new Xunit.Sdk.XunitException("Default sink change during volume changes was not followed within the recording.");
            double switchSeconds = (followedTicks - switchTicks) / (double)Stopwatch.Frequency;
            Assert.True(switchSeconds < 1.0, $"Default sink change during volume changes was followed after {switchSeconds:F2} s.");
            RecordingResult result = await engine.StopAsync();
            Assert.True(result.Succeeded, result.Message);
            int starts = after - before;
            Assert.True(starts <= 25, $"{starts} pactl starts in 10 s with both sources and 120 volume changes.");
        }
    }

    [Fact]
    public async Task VolumeChangesWithoutSinkSwitch_AddAtMostTwoPactlStarts()
    {
        int undisturbed = await CountPactlStartsAsync(volumeChanges: 0);
        int withVolumeChanges = await CountPactlStartsAsync(volumeChanges: 120);
        Assert.True(withVolumeChanges <= undisturbed + 2,
            $"{withVolumeChanges} pactl starts with 120 volume changes vs {undisturbed} without volume changes in 10 s.");
    }

    private static async Task<int> CountPactlStartsAsync(int volumeChanges)
    {
        using var world = new FakePulseWorld();
        world.Update(s =>
        {
            s.Sinks =
            [
                new FakeSink { Index = 0, Name = "sink_a", Description = "Assert A", Freq = 440 },
                new FakeSink { Index = 1, Name = "sink_b", Description = "Assert B", Freq = 1000 },
            ];
            s.Sources = [new FakeSource { Index = 3, Name = "mic_a", Description = "Mic A", Freq = 880 }];
            s.DefaultSource = "mic_a";
        });
        var backend = new LinuxAudioCaptureBackend(world.PactlPath, world.ParecPath, world.CaptureStatePath);
        Assert.True(backend.Availability.IsSupported, backend.Availability.Reason);
        await using var engine = new RecordingEngine(backend, new AudioConversionService());
        RecordingSourceRequest[] sources =
        [
            new RecordingSourceRequest(RecordingSourceKind.System),
            new RecordingSourceRequest(RecordingSourceKind.Microphone),
        ];
        var request = new RecordingRequest(world.SaveFolder, OutputMode.Mixed, RecordingFormat.Wav, 192, 96, sources);
        await engine.StartAsync(request);
        int before = world.PactlLogLines().Length;
        long startedTicks = Stopwatch.GetTimestamp();
        for (int i = 0; i < volumeChanges; i++)
        {
            int volume = i;
            world.Update(s => s.Sinks.Single(x => x.Name == "sink_a").Volume = volume);
            world.AppendEvent("Event 'change' on sink #0");
            await Task.Delay(40);
        }
        double remaining = 10.0 - Stopwatch.GetElapsedTime(startedTicks).TotalSeconds;
        if (remaining > 0)
            await Task.Delay(TimeSpan.FromSeconds(remaining));
        int after = world.PactlLogLines().Length;
        RecordingResult result = await engine.StopAsync();
        Assert.True(result.Succeeded, result.Message);
        return after - before;
    }

    [Fact]
    public async Task DeviceChangeSignalledWhileOneSourceIsBusy_ReachesBoth()
    {
        using var world = new FakePulseWorld();
        world.Update(s =>
        {
            s.Sinks = [new FakeSink { Index = 0, Name = "sink_a", Description = "Assert A", Freq = 440 }];
            s.Sources = [new FakeSource { Index = 3, Name = "mic_a", Description = "Mic A", Freq = 880 }];
        });
        var signal = new DeviceChangeSignal();
        var choice = new ParecDeviceChoice(true, "sink_a.monitor", "Assert A", "No audio output device is available.");
        int callsA = 0;
        int callsB = 0;
        using var gate = new ManualResetEventSlim(false);
        var blocked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Func<CancellationToken, Task<ParecDeviceChoice>> resolverA = async ct =>
        {
            int call = Interlocked.Increment(ref callsA);
            if (call == 2)
            {
                blocked.TrySetResult();
                await Task.Run(() => gate.Wait(TimeSpan.FromSeconds(5)), ct).ConfigureAwait(false);
            }
            return choice;
        };
        Func<CancellationToken, Task<ParecDeviceChoice>> resolverB = _ =>
        {
            Interlocked.Increment(ref callsB);
            return Task.FromResult(choice);
        };
        var sinkA = new TestAudioSink();
        var sinkB = new TestAudioSink();
        var sourceA = new ResilientParecSource(world.ParecPath, "a", "System A", RecordingSourceKind.System, choice, resolverA, signal);
        var sourceB = new ResilientParecSource(world.ParecPath, "b", "System B", RecordingSourceKind.System, choice, resolverB, signal);
        sourceA.Start(sinkA);
        sourceB.Start(sinkB);
        try
        {
            await WaitUntilAsync(() => Volatile.Read(ref callsA) >= 1 && Volatile.Read(ref callsB) >= 1, 3);
            signal.Pulse();
            await blocked.Task.WaitAsync(TimeSpan.FromSeconds(2));
            await WaitUntilAsync(() => Volatile.Read(ref callsB) >= 2, 2);
            signal.Pulse();
            await Task.Delay(100);
            gate.Set();
            await WaitForAsync(
                () => Volatile.Read(ref callsA) >= 3 && Volatile.Read(ref callsB) >= 3,
                TimeSpan.FromSeconds(1.5),
                "A change signalled while one source was busy did not reach both sources.");
        }
        finally
        {
            sourceA.Dispose();
            sourceB.Dispose();
        }
    }

    [Fact]
    public async Task FailingParecExitingImmediately_UsesLittleCpuInFifteenSeconds()
    {
        using var world = new FakePulseWorld();
        world.Update(s =>
        {
            s.Sinks = [new FakeSink { Index = 0, Name = "sink_a", Description = "Assert A", Freq = 440 }];
            s.Sources = [new FakeSource { Index = 3, Name = "mic_a", Description = "Mic A", Freq = 880 }];
            s.ParecFail = true;
        });
        var choice = new ParecDeviceChoice(true, "sink_a.monitor", "Assert A", "No audio output device is available.");
        using var source = new ResilientParecSource(
            world.ParecPath,
            "system",
            "System audio",
            RecordingSourceKind.System,
            choice,
            _ => Task.FromResult(choice));
        var process = Process.GetCurrentProcess();
        TimeSpan cpuBefore = process.TotalProcessorTime;
        var sw = Stopwatch.StartNew();
        source.Start(new TestAudioSink());
        try
        {
            await Task.Delay(TimeSpan.FromSeconds(15));
        }
        finally
        {
            source.Stop();
        }
        TimeSpan cpuUsed = process.TotalProcessorTime - cpuBefore;
        Assert.True(cpuUsed.TotalSeconds < 1.0, $"Supervisor used {cpuUsed.TotalSeconds:F2} s CPU in {sw.Elapsed.TotalSeconds:F1} s with a parec that exits at once.");
    }

    [Fact]
    public async Task DuringFiveSecondRetryWait_NewDefaultSinkIsUsedAtOnce()
    {
        using var world = new FakePulseWorld();
        world.Update(s =>
        {
            s.Sinks =
            [
                new FakeSink { Index = 0, Name = "sink_a", Description = "Assert A", Freq = 440 },
                new FakeSink { Index = 1, Name = "sink_b", Description = "Assert B", Freq = 1000 },
            ];
            s.Sources = [new FakeSource { Index = 3, Name = "mic_a", Description = "Mic A", Freq = 880 }];
            s.ParecFail = true;
        });
        var backend = new LinuxAudioCaptureBackend(world.PactlPath, world.ParecPath, world.CaptureStatePath);
        Assert.True(backend.Availability.IsSupported, backend.Availability.Reason);
        IAudioSource source = await backend.CreateSystemSourceAsync(new AudioCaptureRequest("test", "test"));
        source.Start(new TestAudioSink());
        try
        {
            await WaitUntilAsync(() => world.ParecLogLines().Length >= 6, 12);
            await Task.Delay(200);
            int startsBeforeSwitch = world.ParecLogLines().Length;
            var sw = Stopwatch.StartNew();
            world.Update(s =>
            {
                s.ParecFail = false;
                s.DefaultSink = "sink_b";
            });
            world.AppendEvent("Event 'change' on server #0");
            await WaitForAsync(
                () => world.ParecLogLines().Length > startsBeforeSwitch
                    && world.ParecLogLines().Any(l => l.Contains("sink_b.monitor", StringComparison.Ordinal)),
                TimeSpan.FromSeconds(1),
                "A new default sink during a 5 s retry wait was not used within 1 s.");
            Assert.True(sw.Elapsed < TimeSpan.FromSeconds(1), $"New default sink used after {sw.Elapsed.TotalSeconds:F2} s.");
        }
        finally
        {
            source.Dispose();
            backend.Dispose();
        }
    }

    [Fact]
    public async Task DevicesChanged_EventRaisedWhileHandlerRuns_HandlerIsCalledAgain()
    {
        using var world = new FakePulseWorld();
        world.Update(s =>
        {
            s.Sinks =
            [
                new FakeSink { Index = 0, Name = "sink_a", Description = "Assert A", ActivePort = "analog-output-speaker" },
                new FakeSink { Index = 1, Name = "sink_b", Description = "Assert B", ActivePort = "analog-output-speaker" },
            ];
        });
        var backend = new LinuxAudioCaptureBackend(world.PactlPath, world.ParecPath, world.CaptureStatePath);
        try
        {
            IDeviceChangeNotifier notifier = Assert.IsAssignableFrom<IDeviceChangeNotifier>(backend);
            int count = 0;
            Action handler = () =>
            {
                int n = Interlocked.Increment(ref count);
                if (n == 1)
                {
                    world.Update(s => s.DefaultSink = "sink_b");
                    world.AppendEvent("Event 'change' on server #0");
                    // Give the subscriber time to deliver the event while the handler is still running.
                    Thread.Sleep(300);
                }
            };
            notifier.DevicesChanged += handler;
            try
            {
                await Task.Delay(800);
                world.Update(s => s.Sinks.Single(x => x.Name == "sink_a").ActivePort = "analog-output-headphones");
                world.AppendEvent("Event 'change' on sink #0");
                await WaitUntilAsync(() => Volatile.Read(ref count) >= 2, 6);
            }
            finally
            {
                notifier.DevicesChanged -= handler;
            }
        }
        finally
        {
            backend.Dispose();
            await Task.Delay(200);
        }
    }

    [Fact]
    public async Task DevicesChanged_ContinuousEventStream_IsStillCheckedWithinTwoSeconds()
    {
        using var world = new FakePulseWorld();
        world.Update(s =>
        {
            s.Sinks =
            [
                new FakeSink { Index = 0, Name = "sink_a", Description = "Assert A", ActivePort = "analog-output-speaker" },
                new FakeSink { Index = 1, Name = "sink_b", Description = "Assert B", ActivePort = "analog-output-speaker" },
            ];
        });
        var backend = new LinuxAudioCaptureBackend(world.PactlPath, world.ParecPath, world.CaptureStatePath);
        try
        {
            IDeviceChangeNotifier notifier = Assert.IsAssignableFrom<IDeviceChangeNotifier>(backend);
            int count = 0;
            Action handler = () => Interlocked.Increment(ref count);
            notifier.DevicesChanged += handler;
            try
            {
                await Task.Delay(800);
                world.Update(s => s.Sinks.Single(x => x.Name == "sink_a").ActivePort = "analog-output-headphones");
                using var cts = new CancellationTokenSource();
                Task spam = Task.Run(async () =>
                {
                    while (!cts.IsCancellationRequested)
                    {
                        world.AppendEvent("Event 'change' on sink #0");
                        try { await Task.Delay(80, cts.Token); }
                        catch (OperationCanceledException) { break; }
                    }
                });
                var sw = Stopwatch.StartNew();
                try
                {
                    await WaitUntilAsync(() => Volatile.Read(ref count) >= 1, 4);
                }
                catch (Exception ex)
                {
                    throw new Xunit.Sdk.XunitException(
                        $"{ex.Message} count={Volatile.Read(ref count)} pactl={string.Join(",", world.PactlLogLines().GroupBy(l => l).Select(g => $"{g.Key}x{g.Count()}"))} subs={world.SubscribePids().Length} subAlive={world.SubscribePids().Any(IsProcessAlive)} events={world.EventsLength()}");
                }
                finally
                {
                    cts.Cancel();
                    await spam;
                }
                sw.Stop();
                Assert.True(Volatile.Read(ref count) >= 1);
                Assert.True(sw.Elapsed < TimeSpan.FromSeconds(3.5),
                    $"First device check took {sw.Elapsed.TotalSeconds:F2} s while events kept arriving.");
            }
            finally
            {
                notifier.DevicesChanged -= handler;
            }
        }
        finally
        {
            backend.Dispose();
            await Task.Delay(200);
        }
    }

    [Fact]
    public async Task SubscriberRestart_DetectsChangeMadeWhileSubscriberWasDown()
    {
        using var world = new FakePulseWorld();
        world.Update(s =>
        {
            s.Sinks =
            [
                new FakeSink { Index = 0, Name = "sink_a", Description = "Assert A", ActivePort = "analog-output-speaker" },
                new FakeSink { Index = 1, Name = "sink_b", Description = "Assert B", ActivePort = "analog-output-speaker" },
            ];
        });
        var backend = new LinuxAudioCaptureBackend(world.PactlPath, world.ParecPath, world.CaptureStatePath);
        try
        {
            IDeviceChangeNotifier notifier = Assert.IsAssignableFrom<IDeviceChangeNotifier>(backend);
            int count = 0;
            Action handler = () => Interlocked.Increment(ref count);
            notifier.DevicesChanged += handler;
            try
            {
                await WaitUntilAsync(() => world.SubscribePids().Length >= 1, 5);
                await Task.Delay(800);
                Assert.Equal(0, Volatile.Read(ref count));
                int pid = world.SubscribePids()[^1];
                // Change the device while the subscriber is down and send no event.
                world.Update(s => s.Sinks.Single(x => x.Name == "sink_a").ActivePort = "analog-output-headphones");
                Process.GetProcessById(pid).Kill(entireProcessTree: true);
                await WaitUntilAsync(() => Volatile.Read(ref count) >= 1, 8);
            }
            finally
            {
                notifier.DevicesChanged -= handler;
            }
        }
        finally
        {
            backend.Dispose();
            await Task.Delay(200);
        }
    }

    [Fact]
    public async Task PauseAndResume_AfterDeviceChange_OpensCurrentDeviceWithoutWarning()
    {
        using var world = new FakePulseWorld();
        world.Update(s =>
        {
            s.Sinks =
            [
                new FakeSink { Index = 0, Name = "sink_a", Description = "Assert A", ActivePort = "analog-output-speaker", Freq = 440 },
                new FakeSink { Index = 1, Name = "sink_b", Description = "Assert B", ActivePort = "analog-output-speaker", Freq = 1000 },
            ];
        });
        var messages = new List<RecordingMessage>();
        int parecBeforeResume = 0;
        int messagesAtResume = 0;
        (RecordingResult result, float[][] tracks) = await RecordAsync(world,
            new RecordingSourceRequest(RecordingSourceKind.System),
            async engine =>
            {
                engine.Message += m => messages.Add(m);
                await Task.Delay(800);
                world.Update(s => s.DefaultSink = "sink_b");
                world.AppendEvent("Event 'change' on server #0");
                await WaitUntilAsync(() => world.ParecLogLines().Any(l => l.Contains("--device=sink_b.monitor", StringComparison.Ordinal)), 3);
                await Task.Delay(800);
                await engine.PauseAsync();
                await Task.Delay(400);
                parecBeforeResume = world.ParecLogLines().Length;
                messagesAtResume = messages.Count;
                await engine.ResumeAsync();
                await Task.Delay(1600);
            });

        Assert.True(result.Succeeded, result.Message);
        string[] parecAfterResume = world.ParecLogLines().Skip(parecBeforeResume).ToArray();
        Assert.DoesNotContain(parecAfterResume, l => l.Contains("--device=sink_a.monitor", StringComparison.Ordinal));
        Assert.Contains(parecAfterResume, l => l.Contains("--device=sink_b.monitor", StringComparison.Ordinal));
        List<RecordingMessage> messagesAfterResume = messages.Skip(messagesAtResume).ToList();
        Assert.DoesNotContain(messagesAfterResume, m => m.IsWarning);
        float[] mono = tracks[0];
        double duration = mono.Length / 2 / 48000.0;
        Assert.True(AmplitudeAt(Segment(mono, duration - 1.0, duration - 0.1), 1000) > 0.15,
            "Current device tone missing after resume.");
        Assert.True(AmplitudeAt(Segment(mono, duration - 1.0, duration - 0.1), 440) < 0.05,
            "Old device tone after resume.");
    }

    [Fact]
    public async Task OneApp_FallbackPath_LoopbackFollowsDefaultSink_AndRestoresToCurrentDefault()
    {
        using var world = new FakePulseWorld();
        world.Update(s =>
        {
            s.ProbeSupport = false;
            s.Sinks =
            [
                new FakeSink { Index = 0, Name = "sink_a", Description = "Assert A", Freq = 0 },
                new FakeSink { Index = 1, Name = "sink_b", Description = "Assert B", Freq = 0 },
            ];
            s.Inputs =
            [
                new FakeInput { Index = 20, Sink = 0, App = "AppA", Pid = Environment.ProcessId, Freq = 440 },
            ];
        });
        int loopbackSinkDuringRecording = -1;
        (RecordingResult result, float[][] tracks) = await RecordAsync(world,
            new RecordingSourceRequest(RecordingSourceKind.Application, "pulse:AppA", "AppA"),
            async engine =>
            {
                await Task.Delay(900);
                world.Update(s => s.DefaultSink = "sink_b");
                world.AppendEvent("Event 'change' on server #0");
                await WaitUntilAsync(() => world.ReadState().Inputs.Any(i => i.OwnerModule >= 0 && i.Sink == 1), 4);
                loopbackSinkDuringRecording = world.ReadState().Inputs.Single(i => i.OwnerModule >= 0).Sink;
                world.Update(s => s.Sinks.RemoveAll(x => x.Name == "sink_a"));
                world.AppendEvent("Event 'remove' on sink #0");
                await Task.Delay(1200);
            });

        Assert.True(result.Succeeded, result.Message);
        Assert.Equal(1, loopbackSinkDuringRecording);
        float[] mono = tracks[0];
        Assert.True(AmplitudeAt(Segment(mono, 0.4, 1.0), 440) > 0.15, "Missing app tone before the default sink changed.");
        FakeInput appAfterStop = world.ReadState().Inputs.Single(i => i.App == "AppA");
        Assert.Equal(1, appAfterStop.Sink);
    }

    [Fact]
    public async Task DevicesChanged_AddHandlerReturnsFast_AndChangeDuringSnapshotIsReported()
    {
        using var world = new FakePulseWorld();
        world.Update(s =>
        {
            s.Sinks =
            [
                new FakeSink { Index = 0, Name = "sink_a", Description = "Assert A", ActivePort = "analog-output-speaker" },
                new FakeSink { Index = 1, Name = "sink_b", Description = "Assert B", ActivePort = "analog-output-speaker" },
            ];
        });
        var backend = new LinuxAudioCaptureBackend(world.PactlPath, world.ParecPath, world.CaptureStatePath);
        // Only the snapshot taken while subscribing hangs; the constructor's availability probe has finished.
        world.Update(s => s.HangUntil["info"] = UnixNow() + 1.5);
        try
        {
            IDeviceChangeNotifier notifier = Assert.IsAssignableFrom<IDeviceChangeNotifier>(backend);
            int count = 0;
            Action handler = () => Interlocked.Increment(ref count);
            var addWatch = Stopwatch.StartNew();
            notifier.DevicesChanged += handler;
            addWatch.Stop();
            try
            {
                Assert.True(addWatch.Elapsed < TimeSpan.FromMilliseconds(300),
                    $"Adding DevicesChanged took {addWatch.Elapsed.TotalMilliseconds:F0} ms: it waited for pactl.");
                // Change the device while the first snapshot is still hanging in pactl info.
                await Task.Delay(150);
                world.Update(s => s.Sinks.Single(x => x.Name == "sink_a").ActivePort = "analog-output-headphones");
                world.AppendEvent("Event 'change' on sink #0");
                await WaitUntilAsync(() => Volatile.Read(ref count) >= 1, 6);
                world.Update(s => s.DefaultSink = "sink_b");
                world.AppendEvent("Event 'change' on server #0");
                await WaitUntilAsync(() => Volatile.Read(ref count) >= 2, 6);
            }
            finally
            {
                notifier.DevicesChanged -= handler;
            }
        }
        finally
        {
            backend.Dispose();
            await Task.Delay(200);
        }
    }

    private static double AmplitudeAt(float[] stereo, double frequency)
    {
        int frames = stereo.Length / 2;
        double real = 0, imaginary = 0, weightSum = 0;
        for (int i = 0; i < frames; i++)
        {
            double window = 0.5 - 0.5 * Math.Cos(2 * Math.PI * i / Math.Max(1, frames - 1));
            double sample = (stereo[i * 2] + stereo[i * 2 + 1]) * 0.5;
            real += sample * window * Math.Cos(2 * Math.PI * frequency * i / 48_000);
            imaginary += sample * window * Math.Sin(2 * Math.PI * frequency * i / 48_000);
            weightSum += window;
        }
        return weightSum > 0 ? 2 * Math.Sqrt(real * real + imaginary * imaginary) / weightSum : 0;
    }

    private static double Rms(float[] stereo)
    {
        if (stereo.Length == 0)
            return 0;
        double sum = 0;
        for (int i = 0; i < stereo.Length; i++)
            sum += stereo[i] * stereo[i];
        return Math.Sqrt(sum / stereo.Length);
    }

    private static double PulseOnsetSeconds(float[] stereo, double frequency)
    {
        double total = stereo.Length / 2 / 48000.0;
        double window = -1;
        for (double t = 0; t + 0.05 <= total; t += 0.01)
        {
            if (AmplitudeAt(Segment(stereo, t, t + 0.05), frequency) > 0.1)
            {
                window = t;
                break;
            }
        }
        if (window < 0)
            return -1;
        int start = (int)Math.Max(0, (window - 0.03) * 48000) * 2;
        for (int i = start; i + 1 < stereo.Length; i += 2)
        {
            if (Math.Abs(stereo[i]) > 1e-7 || Math.Abs(stereo[i + 1]) > 1e-7)
                return i / 2 / 48000.0;
        }
        return -1;
    }

    private static async Task WaitUntilAsync(Func<bool> condition, double timeoutSeconds)
    {
        var sw = Stopwatch.StartNew();
        while (!condition())
        {
            if (sw.Elapsed.TotalSeconds > timeoutSeconds)
                throw new Xunit.Sdk.XunitException($"Condition not met within {timeoutSeconds}s.");
            await Task.Delay(50);
        }
    }

    private static async Task WaitForAsync(Func<bool> condition, TimeSpan timeout, string message)
    {
        var sw = Stopwatch.StartNew();
        while (!condition())
        {
            if (sw.Elapsed >= timeout)
                throw new Xunit.Sdk.XunitException(message);
            await Task.Delay(10);
        }
    }

    private static bool IsProcessAlive(int pid)
    {
        if (Directory.Exists($"/proc/{pid}"))
        {
            try
            {
                string stat = File.ReadAllText($"/proc/{pid}/stat");
                int close = stat.LastIndexOf(')');
                if (close >= 0 && close + 2 < stat.Length && stat[close + 2] != 'Z')
                    return true;
            }
            catch (IOException)
            {
            }
        }
        try
        {
            using var p = Process.GetProcessById(pid);
            return !p.HasExited;
        }
        catch (ArgumentException)
        {
            return false;
        }
    }

    private sealed class TestAudioSink : IAudioSink
    {
        public long DroppedFrames => 0;
        public bool Write(ReadOnlySpan<float> samples, long firstFrame, long timestampTicks, int sampleRate, int channels) => true;
    }
}

internal sealed class FakeSink
{
    [JsonPropertyName("index")] public int Index { get; set; }
    [JsonPropertyName("name")] public string Name { get; set; } = "";
    [JsonPropertyName("description")] public string Description { get; set; } = "";
    [JsonPropertyName("active_port")] public string ActivePort { get; set; } = "";
    [JsonPropertyName("freq")] public double Freq { get; set; }
    [JsonPropertyName("volume")] public int Volume { get; set; }
    [JsonPropertyName("capture_sink")] public bool CaptureSink { get; set; }
}

internal sealed class FakeSource
{
    [JsonPropertyName("index")] public int Index { get; set; }
    [JsonPropertyName("name")] public string Name { get; set; } = "";
    [JsonPropertyName("description")] public string Description { get; set; } = "";
    [JsonPropertyName("freq")] public double Freq { get; set; }
}

internal sealed class FakeInput
{
    [JsonPropertyName("index")] public int Index { get; set; }
    [JsonPropertyName("sink")] public int Sink { get; set; }
    [JsonPropertyName("app")] public string App { get; set; } = "";
    [JsonPropertyName("pid")] public int Pid { get; set; }
    [JsonPropertyName("freq")] public double Freq { get; set; }
    [JsonPropertyName("owner_module")] public int OwnerModule { get; set; } = -1;
}

internal sealed class FakeModule
{
    [JsonPropertyName("index")] public int Index { get; set; }
    [JsonPropertyName("module")] public string Module { get; set; } = "";
    [JsonPropertyName("args")] public string Args { get; set; } = "";
}

internal sealed class FakeState
{
    [JsonPropertyName("server")] public bool Server { get; set; } = true;
    [JsonPropertyName("default_sink")] public string? DefaultSink { get; set; } = "sink_a";
    [JsonPropertyName("default_source")] public string? DefaultSource { get; set; } = "mic_a";
    [JsonPropertyName("sinks")] public List<FakeSink> Sinks { get; set; } = [];
    [JsonPropertyName("sources")] public List<FakeSource> Sources { get; set; } = [];
    [JsonPropertyName("sink_inputs")] public List<FakeInput> Inputs { get; set; } = [];
    [JsonPropertyName("modules")] public List<FakeModule> Modules { get; set; } = [];
    [JsonPropertyName("next_module_id")] public int NextModuleId { get; set; } = 70;
    [JsonPropertyName("probe_support")] public bool ProbeSupport { get; set; } = true;
    [JsonPropertyName("pulse_start")] public double? PulseStart { get; set; }
    [JsonPropertyName("pulse_end")] public double? PulseEnd { get; set; }
    [JsonPropertyName("pulse_freq")] public double PulseFreq { get; set; } = 1000;
    [JsonPropertyName("fail_until")] public Dictionary<string, double> FailUntil { get; set; } = [];
    [JsonPropertyName("hang_until")] public Dictionary<string, double> HangUntil { get; set; } = [];
    [JsonPropertyName("parec_fail")] public bool ParecFail { get; set; }
}

internal sealed class FakePulseWorld : IDisposable
{
    private readonly object _stateLock = new();
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };

    public string Root { get; }
    public string StatePath { get; }
    public string CaptureStatePath { get; }
    public string EventsPath { get; }
    public string PactlLogPath { get; }
    public string ParecLogPath { get; }
    public string SubscribePidsPath { get; }
    public string SaveFolder { get; }
    public string PactlPath { get; }
    public string ParecPath { get; }

    public FakePulseWorld()
    {
        Root = Path.Combine(Path.GetTempPath(), "sar_device_tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Root);
        SaveFolder = Path.Combine(Root, "recordings");
        Directory.CreateDirectory(SaveFolder);
        StatePath = Path.Combine(Root, "state.json");
        CaptureStatePath = Path.Combine(Root, "capture-modules.txt");
        EventsPath = Path.Combine(Root, "events.log");
        PactlLogPath = Path.Combine(Root, "pactl.log");
        ParecLogPath = Path.Combine(Root, "parec.log");
        SubscribePidsPath = Path.Combine(Root, "subscribe.pids");
        PactlPath = Path.Combine(Root, "fake_pactl.py");
        ParecPath = Path.Combine(Root, "fake_parec.py");
        File.WriteAllText(EventsPath, "");
        File.WriteAllText(PactlLogPath, "");
        File.WriteAllText(ParecLogPath, "");
        File.WriteAllText(SubscribePidsPath, "");
        Update(_ => { });
        File.WriteAllText(PactlPath, PactlScript.TrimStart('\n'));
        File.WriteAllText(ParecPath, ParecScript.TrimStart('\n'));
        Environment.SetEnvironmentVariable("SAR_FAKE_ROOT", Root);
        Environment.SetEnvironmentVariable("SAR_FAKE_STATE", StatePath);
        Environment.SetEnvironmentVariable("SAR_FAKE_EVENTS", EventsPath);
        Environment.SetEnvironmentVariable("SAR_FAKE_PACTL_LOG", PactlLogPath);
        Environment.SetEnvironmentVariable("SAR_FAKE_PAREC_LOG", ParecLogPath);
        Environment.SetEnvironmentVariable("SAR_FAKE_SUB_PIDS", SubscribePidsPath);
        MakeExecutable(PactlPath);
        MakeExecutable(ParecPath);
    }

    private static void MakeExecutable(string path)
    {
        using var chmod = Process.Start(new ProcessStartInfo("chmod", $"+x {path}") { UseShellExecute = false });
        chmod?.WaitForExit();
    }

    public FakeState ReadState()
    {
        lock (_stateLock)
            return JsonSerializer.Deserialize<FakeState>(File.ReadAllText(StatePath), JsonOptions)!;
    }

    public void Update(Action<FakeState> mutate)
    {
        lock (_stateLock)
        {
            FakeState state = File.Exists(StatePath)
                ? JsonSerializer.Deserialize<FakeState>(File.ReadAllText(StatePath), JsonOptions)!
                : new FakeState();
            mutate(state);
            string tmp = StatePath + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(state, JsonOptions));
            File.Move(tmp, StatePath, overwrite: true);
        }
    }

    public void AppendEvent(string line)
    {
        lock (_stateLock)
            File.AppendAllText(EventsPath, line + "\n");
    }

    public int EventsLength() => ReadLinesShared(EventsPath).Length;

    public string[] PactlLogLines() => ReadLinesShared(PactlLogPath);
    public string[] ParecLogLines() => ReadLinesShared(ParecLogPath);

    public int[] AllParecPids() => ParecLogLines()
        .Select(l => l.Split('|'))
        .Where(p => p.Length >= 2 && int.TryParse(p[1], out _))
        .Select(p => int.Parse(p[1]))
        .Distinct()
        .ToArray();

    public int[] SubscribePids() => ReadLinesShared(SubscribePidsPath)
        .Where(l => int.TryParse(l, out _))
        .Select(int.Parse)
        .ToArray();

    private static string[] ReadLinesShared(string path)
    {
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            using var reader = new StreamReader(stream);
            return reader.ReadToEnd().Split('\n', StringSplitOptions.RemoveEmptyEntries);
        }
        catch (IOException)
        {
            return [];
        }
    }

    public void Dispose()
    {
        try { Directory.Delete(Root, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    private const string PactlScript = """
#!/usr/bin/env python3
import json, os, sys, time

root = os.environ["SAR_FAKE_ROOT"]
state_path = os.environ["SAR_FAKE_STATE"]
log_path = os.environ["SAR_FAKE_PACTL_LOG"]
args = sys.argv[1:]

def log(line):
    with open(log_path, "a") as f:
        f.write(line + "\n")

def load():
    with open(state_path) as f:
        return json.load(f)

def save(state):
    tmp = state_path + ".py.tmp"
    with open(tmp, "w") as f:
        json.dump(state, f, indent=2)
    os.replace(tmp, state_path)

if args == ["subscribe"]:
    log("subscribe")
    with open(os.environ["SAR_FAKE_SUB_PIDS"], "a") as f:
        f.write(str(os.getpid()) + "\n")
    events = os.environ["SAR_FAKE_EVENTS"]
    pos = 0
    while True:
        try:
            with open(events) as f:
                f.seek(pos)
                data = f.read()
                pos = f.tell()
            if data:
                sys.stdout.write(data)
                sys.stdout.flush()
        except FileNotFoundError:
            pass
        time.sleep(0.03)

log(" ".join(args))
state = load()

def fail(msg):
    sys.stderr.write(msg + "\n")
    sys.exit(1)

key = " ".join(args[2:]) if args[:2] == ["-f", "json"] else " ".join(args)
if key == "list sinks" or key == "list short sinks":
    key = "list sinks"
elif key == "list sources" or key == "list short sources":
    key = "list sources"
hangs = state.get("hang_until", {})
if key in hangs:
    remaining = hangs[key] - time.time()
    if remaining > 0:
        time.sleep(remaining)
failures = state.get("fail_until", {})
if key in failures and time.time() < failures[key]:
    fail("Injected failure: " + key)

if not state.get("server", True):
    fail("Connection failure: Connection refused")

if args == ["info"]:
    print("Server Name: fake-pulse")
    print("Default Sink: " + (state.get("default_sink") or ""))
    print("Default Source: " + (state.get("default_source") or ""))
    sys.exit(0)

if args[:1] == ["get-default-sink"]:
    print(state.get("default_sink") or "")
    sys.exit(0)
if args[:1] == ["get-default-source"]:
    print(state.get("default_source") or "")
    sys.exit(0)

if args == ["move-sink-input"] or args[:1] == ["move-sink-input"]:
    idx = int(args[1]); target = args[2]
    for s in state["sinks"]:
        if s["name"] == target:
            for inp in state["sink_inputs"]:
                if inp["index"] == idx:
                    inp["sink"] = s["index"]
            save(state)
            sys.exit(0)
    fail("No such sink " + target)

if args[:1] == ["load-module"]:
    module = args[1]
    rest = args[2:]
    module_id = state.get("next_module_id", 70)
    state["next_module_id"] = module_id + 1
    if module == "module-null-sink":
        sink_name = ""
        for part in " ".join(rest).split():
            if part.startswith("sink_name="):
                sink_name = part.split("=", 1)[1]
        max_index = max([s["index"] for s in state["sinks"]], default=-1)
        state["sinks"].append({
            "index": max_index + 1,
            "name": sink_name,
            "description": "Null Output",
            "active_port": "",
            "freq": 0,
            "volume": 0,
            "capture_sink": True,
        })
    if module == "module-loopback":
        sink_name = ""
        for part in " ".join(rest).split():
            if part.startswith("sink="):
                sink_name = part.split("=", 1)[1]
        sink = next((s for s in state["sinks"] if s["name"] == sink_name), None)
        max_input = max([i["index"] for i in state["sink_inputs"]], default=-1)
        state["sink_inputs"].append({
            "index": max_input + 1,
            "sink": sink["index"] if sink is not None else 0,
            "app": "Loopback",
            "pid": 1,
            "freq": 0,
            "owner_module": module_id,
        })
    state["modules"].append({"index": module_id, "module": module, "args": " ".join(rest)})
    save(state)
    print(module_id)
    sys.exit(0)

if args[:1] == ["unload-module"]:
    module_id = int(args[1])
    state["modules"] = [m for m in state["modules"] if m["index"] != module_id]
    state["sink_inputs"] = [i for i in state["sink_inputs"] if i.get("owner_module", -1) != module_id]
    save(state)
    sys.exit(0)

if args[:1] == ["list"] and len(args) >= 2 and args[1] == "modules":
    for m in state.get("modules", []):
        print(f'{m["index"]}\t{m["module"]} {" ".join(m["args"].split())}'.strip())
    sys.exit(0)

if args[:2] == ["-f", "json"] and args[2:4] == ["list", "sinks"]:
    out = []
    for s in state["sinks"]:
        out.append({
            "index": s["index"],
            "name": s["name"],
            "description": s["description"],
            "active_port": s.get("active_port", ""),
            "volume": s.get("volume", 0),
        })
    print(json.dumps(out))
    sys.exit(0)

if args[:2] == ["-f", "json"] and args[2:4] == ["list", "sources"]:
    out = []
    for s in state["sinks"]:
        out.append({
            "index": 1000 + s["index"],
            "name": s["name"] + ".monitor",
            "description": "Monitor of " + s["description"],
            "monitor_of_sink": s["index"],
        })
    for src in state["sources"]:
        out.append({
            "index": src["index"],
            "name": src["name"],
            "description": src["description"],
        })
    print(json.dumps(out))
    sys.exit(0)

if args[:2] == ["-f", "json"] and args[2:4] == ["list", "sink-inputs"]:
    out = []
    for inp in state["sink_inputs"]:
        out.append({
            "index": inp["index"],
            "sink": inp["sink"],
            "owner_module": inp.get("owner_module", -1),
            "properties": {
                "application.name": inp["app"],
                "application.process.id": str(inp["pid"]),
            },
            "corked": False,
        })
    print(json.dumps(out))
    sys.exit(0)

# Text fallbacks used by older parsing paths.
if args[:2] == ["list", "sinks"]:
    for s in state["sinks"]:
        print(f"Sink #{s['index']}")
        print(f"\tName: {s['name']}")
        print(f"\tDescription: {s['description']}")
        print(f"\tActive Port: {s.get('active_port', '')}")
        print(f"\tMonitor Source: {s['name']}.monitor")
    sys.exit(0)

if args[:2] == ["list", "sources"]:
    for src in state["sources"]:
        print(f"Source #{src['index']}")
        print(f"\tName: {src['name']}")
        print(f"\tDescription: {src['description']}")
    for s in state["sinks"]:
        print(f"Source #{1000 + s['index']}")
        print(f"\tName: {s['name']}.monitor")
        print(f"\tDescription: Monitor of {s['description']}")
        print(f"\tMonitor of Sink: {s['index']}")
    sys.exit(0)

if args[:2] == ["list", "sink-inputs"]:
    for inp in state["sink_inputs"]:
        print(f"Sink Input #{inp['index']}")
        print(f"\tSink: {inp['sink']}")
        print(f"\tOwner Module: {inp.get('owner_module', -1)}")
        print(f"\tapplication.name = \"{inp['app']}\"")
        print(f"\tapplication.process.id = \"{inp['pid']}\"")
    sys.exit(0)

if args[:1] == ["--help"]:
    print("pactl")
    sys.exit(0)
fail("unsupported pactl arguments: " + " ".join(args))
""";

    private const string ParecScript = """
#!/usr/bin/env python3
import json, math, os, struct, sys, time

root = os.environ["SAR_FAKE_ROOT"]
state_path = os.environ["SAR_FAKE_STATE"]
log_path = os.environ["SAR_FAKE_PAREC_LOG"]
args = sys.argv[1:]
device = None
monitor_stream = None
is_probe = False
for a in args:
    if a.startswith("--device="):
        device = a.split("=", 1)[1]
    elif a.startswith("--monitor-stream="):
        monitor_stream = int(a.split("=", 1)[1])
    elif a.startswith("--client-name=") and "Probe" in a:
        is_probe = True

with open(log_path, "a") as f:
    f.write(f'{device}|{os.getpid()}|{" ".join(args)}\n')

def load():
    with open(state_path) as f:
        return json.load(f)

try:
    if load().get("parec_fail", False):
        sys.exit(1)
except (ValueError, OSError):
    pass

def frequency(state):
    if device is None:
        return 0.0
    if not device.endswith(".monitor"):
        for src in state.get("sources", []):
            if src["name"] == device:
                return src.get("freq", 0.0)
        return None
    sink_name = device[:-8]
    sink = next((s for s in state.get("sinks", []) if s["name"] == sink_name), None)
    if sink is None:
        return None
    if monitor_stream is not None:
        inp = next((i for i in state.get("sink_inputs", []) if i["index"] == monitor_stream), None)
        if inp is None:
            return None
        if inp["sink"] != sink["index"]:
            return 0.0
        return inp.get("freq", 0.0)
    if sink.get("capture_sink"):
        for inp in state.get("sink_inputs", []):
            if inp["sink"] == sink["index"]:
                return inp.get("freq", 0.0)
        return 0.0
    return sink.get("freq", 0.0)

if is_probe:
    state = load()
    if not state.get("probe_support", True):
        sys.stderr.write("Failure: Not supported\n")
        sys.exit(1)

rate = 48000
chunk = 960
chunk_seconds = chunk / rate
phase = 0.0
try:
    state = load()
    freq = frequency(state)
    if freq is None:
        sys.exit(1)
    # Sample frame n is at anchor + n/rate on the process's sample clock, and chunks are written
    # on exact 20 ms deadlines from that anchor, so the recorded track follows the sample clock
    # without drifting against wall time and the pulse lands on an exact sample.
    anchor = time.time()
    frame = 0
    next_write = anchor
    while True:
        state = load()
        base_freq = frequency(state)
        if base_freq is None:
            sys.exit(1)
        pulse_start = state.get("pulse_start")
        pulse_end = state.get("pulse_end")
        pulse_freq = state.get("pulse_freq", 1000.0)
        samples = []
        for i in range(chunk):
            t = anchor + (frame + i) / rate
            if pulse_start is not None and pulse_end is not None and pulse_start <= t <= pulse_end:
                freq = pulse_freq
            else:
                freq = base_freq
            if freq > 0:
                value = 0.3 * math.sin(phase)
                phase += 2 * math.pi * freq / rate
                if phase > 2 * math.pi * 1000:
                    phase -= 2 * math.pi * 1000
            else:
                value = 0.0
            v = int(max(-1.0, min(1.0, value)) * 32767)
            samples.append(v)
        data = struct.pack("<" + "h" * (chunk * 2), *[x for v in samples for x in (v, v)])
        sys.stdout.buffer.write(data)
        sys.stdout.buffer.flush()
        frame += chunk
        next_write += chunk_seconds
        delay = next_write - time.time()
        if delay > 0:
            time.sleep(delay)
except BrokenPipeError:
    sys.exit(0)
except KeyboardInterrupt:
    sys.exit(0)
""";
}
