using TezaSoe.SystemAudioRecording.Audio.MacOS;
using TezaSoe.SystemAudioRecording.Core.Audio;
using TezaSoe.SystemAudioRecording.Core.Models;
using Xunit;

namespace TezaSoe.SystemAudioRecording.Audio.MacOS.Tests;

public class CaptureSourceTests
{
    [Fact]
    public void Tap_failed_first_start_retries_and_never_reports_a_terminal_fault()
    {
        var fake = new FakeMacNative();
        fake.TapStartScript.Enqueue((false, "first tap start failed"));
        var faults = new List<SourceFault>();
        using var source = TestSources.CreateTap(fake);
        source.Faulted += faults.Add;
        var sink = new RecordingSink();

        source.Start(sink);
        Assert.True(WaitFor.Until(() => fake.Snapshot().Length >= 2 && fake.Snapshot()[1].StartCalls >= 1));
        source.Stop();
        source.Dispose();

        Assert.DoesNotContain(faults, fault => fault.IsTerminal);
        TestSources.AssertEverySessionDestroyedOnce(fake);
    }

    [Fact]
    public void Tap_recreate_failures_keep_retrying_without_ending_the_recording()
    {
        var fake = new FakeMacNative();
        var faults = new List<SourceFault>();
        using var source = TestSources.CreateTap(fake);
        source.Faulted += faults.Add;
        var sink = new RecordingSink();

        source.Start(sink);
        Assert.True(WaitFor.Until(() => fake.Snapshot()[0].StartCalls >= 1));
        fake.TapCreateFailuresRemaining = 2;
        fake.TapReadFailuresRemaining = 1;

        Assert.True(WaitFor.Until(() => fake.Snapshot().Length >= 2 && fake.Snapshot()[1].StartCalls >= 1, 5000));
        source.Stop();
        source.Dispose();

        Assert.DoesNotContain(faults, fault => fault.IsTerminal);
        TestSources.AssertEverySessionDestroyedOnce(fake);
    }

    [Fact]
    public void Tap_stop_during_a_blocked_start_destroys_the_session_once()
    {
        var fake = new FakeMacNative { TapStartEntered = new ManualResetEventSlim(), TapStartGate = new ManualResetEventSlim() };
        using var source = TestSources.CreateTap(fake);
        var sink = new RecordingSink();

        source.Start(sink);
        Assert.True(fake.TapStartEntered!.Wait(2000));

        Task stopTask = Task.Run(source.Stop);
        Assert.True(stopTask.Wait(5000));
        fake.TapStartGate!.Set();

        Assert.True(WaitFor.Until(() => fake.Snapshot()[0].DestroyCalls == 1));
        source.Dispose();
        TestSources.AssertEverySessionDestroyedOnce(fake);
    }

    [Fact]
    public void Mic_lost_device_fills_silence_and_a_returning_device_resumes_without_terminal_fault()
    {
        var fake = new FakeMacNative { InputDevices = new[] { TestSources.Device(1, "builtin", true) } };
        var notifier = new FakeDeviceChangeNotifier();
        var faults = new List<SourceFault>();
        var sink = new RecordingSink();
        using var source = TestSources.CreateMic(fake, notifier);
        source.Faulted += faults.Add;

        source.Start(sink);
        Assert.True(WaitFor.Until(() => fake.Snapshot()[0].StartCalls >= 1 && fake.Snapshot()[0].ReadCalls >= 1));

        fake.InputDevices = Array.Empty<InputDeviceInfo>();
        notifier.Trigger();
        Assert.True(WaitFor.Until(() => fake.Snapshot()[0].DestroyCalls == 1));
        Assert.True(WaitFor.Until(() => sink.WriteCount > 0));

        fake.InputDevices = new[] { TestSources.Device(2, "fallback", true) };
        notifier.Trigger();
        Assert.True(WaitFor.Until(() => fake.Snapshot().Length >= 2 && fake.Snapshot()[1].StartCalls >= 1));
        Assert.Equal((uint)2, fake.Snapshot()[1].DeviceId);

        source.Stop();
        source.Dispose();

        Assert.DoesNotContain(faults, fault => fault.IsTerminal);
        TestSources.AssertEverySessionDestroyedOnce(fake);
    }

    [Fact]
    public void Mic_fallback_reports_builtin_status_across_airpods_to_builtin_to_airpods()
    {
        var fake = new FakeMacNative
        {
            InputDevices = new[]
            {
                TestSources.Device(1, "airpods", true, isBuiltIn: false),
                TestSources.Device(2, "builtin", false, isBuiltIn: true),
            },
        };
        var notifier = new FakeDeviceChangeNotifier();
        var faults = new List<SourceFault>();
        var sink = new RecordingSink();
        using var source = CoreAudioMicrophoneSource.CreateForTesting("mic", "AirPods", 1, "airpods", notifier, fake);
        source.Faulted += faults.Add;

        source.Start(sink);
        Assert.True(WaitFor.Until(() => fake.Snapshot()[0].StartCalls >= 1 && fake.Snapshot()[0].ReadCalls >= 1));
        Assert.Equal(false, source.IsBuiltInDevice);

        fake.InputDevices = new[] { TestSources.Device(2, "builtin", true, isBuiltIn: true) };
        notifier.Trigger();
        Assert.True(WaitFor.Until(() => fake.Snapshot().Length >= 2 && fake.Snapshot()[1].StartCalls >= 1 && source.IsBuiltInDevice == true));
        Assert.Equal((uint)2, fake.Snapshot()[1].DeviceId);

        fake.InputDevices = new[]
        {
            TestSources.Device(1, "airpods", true, isBuiltIn: false),
            TestSources.Device(2, "builtin", false, isBuiltIn: true),
        };
        notifier.Trigger();
        Assert.True(WaitFor.Until(() => fake.Snapshot().Length >= 3 && fake.Snapshot()[2].StartCalls >= 1 && source.IsBuiltInDevice == false));
        Assert.Equal((uint)1, fake.Snapshot()[2].DeviceId);

        source.Stop();
        source.Dispose();

        Assert.DoesNotContain(faults, fault => fault.IsTerminal);
        TestSources.AssertEverySessionDestroyedOnce(fake);
    }

    [Fact]
    public void Mic_stop_during_a_blocked_start_destroys_the_session_once()
    {
        var fake = new FakeMacNative
        {
            InputDevices = new[] { TestSources.Device(1, "builtin", true) },
            MicStartEntered = new ManualResetEventSlim(),
            MicStartGate = new ManualResetEventSlim(),
        };
        using var source = TestSources.CreateMic(fake);
        var sink = new RecordingSink();

        Task startTask = Task.Run(() => source.Start(sink));
        Assert.True(fake.MicStartEntered!.Wait(2000));

        Task stopTask = Task.Run(source.Stop);
        Assert.True(stopTask.Wait(5000));
        fake.MicStartGate!.Set();
        Assert.True(startTask.Wait(3000));

        Assert.True(WaitFor.Until(() => fake.Snapshot()[0].DestroyCalls == 1));
        source.Dispose();
        TestSources.AssertEverySessionDestroyedOnce(fake);
    }

    [Fact]
    public void Mic_stall_reports_recovery_when_blocks_return()
    {
        int delivered = 0;
        var fake = new FakeMacNative
        {
            InputDevices = new[] { TestSources.Device(1, "builtin", true) },
            OnMicRead = (_, _) => Volatile.Read(ref delivered) == 0 ? FakeReadResult.Silence() : FakeReadResult.Block(),
        };
        var notifier = new FakeDeviceChangeNotifier();
        var faults = new List<SourceFault>();
        var sink = new RecordingSink();
        using var source = TestSources.CreateMic(fake, notifier);
        source.Faulted += faults.Add;

        source.Start(sink);
        Assert.True(WaitFor.Until(() => faults.Any(f => !f.IsTerminal && f.Kind == FaultKind.DeviceChanged && f.Message.Contains("has not delivered audio")), 8000));
        Volatile.Write(ref delivered, 1);
        Assert.True(WaitFor.Until(() => faults.Any(f => f.IsRecovery && f.Kind == FaultKind.DeviceChanged), 3000));

        source.Stop();
        source.Dispose();
        TestSources.AssertEverySessionDestroyedOnce(fake);
    }
}
