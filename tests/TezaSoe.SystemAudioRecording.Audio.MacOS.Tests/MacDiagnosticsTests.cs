using TezaSoe.SystemAudioRecording.Audio.MacOS;
using Xunit;

namespace TezaSoe.SystemAudioRecording.Audio.MacOS.Tests;

[CollectionDefinition("mac-diagnostics", DisableParallelization = true)]
public class MacDiagnosticsCollection
{
}

[Collection("mac-diagnostics")]
public class MacDiagnosticsTests : IDisposable
{
    private readonly string _path = Path.Combine(Path.GetTempPath(), $"sar-diag-{Guid.NewGuid():N}.log");

    public void Dispose()
    {
        MacDiagnostics.ConfigureForTests(null);
        if (File.Exists(_path))
            File.Delete(_path);
    }

    [Fact]
    public void Tap_start_first_callback_and_recreate_are_logged_with_timestamps()
    {
        MacDiagnostics.ConfigureForTests(_path);
        var fake = new FakeMacNative { TapStartSucceeds = true };
        fake.TapStartScript.Enqueue((false, "Could not start the tap (Core Audio error -10851)"));
        int reads = 0;
        fake.OnTapRead = (_, _) => Interlocked.Increment(ref reads) == 1 ? FakeReadResult.Failure() : FakeReadResult.Block();
        var sink = new RecordingSink();
        using var source = TestSources.CreateTap(fake);

        source.Start(sink);
        Assert.True(WaitFor.Until(() => File.Exists(_path) && File.ReadAllText(_path).Contains("first callback")));
        source.Stop();
        source.Dispose();

        string log = File.ReadAllText(_path);
        Assert.Contains("Start enter", log);
        Assert.Contains("Start return", log);
        Assert.Contains("TapCreate ok", log);
        Assert.Contains("-10851", log);
        Assert.Contains("first callback", log);
        Assert.Matches(@"\d{4}-\d{2}-\d{2}T\d{2}:\d{2}:\d{2}\.\d{3}", log);
    }

    [Fact]
    public void Microphone_start_attempt_and_first_callback_are_logged()
    {
        MacDiagnostics.ConfigureForTests(_path);
        var fake = new FakeMacNative { InputDevices = new[] { TestSources.Device(1, "builtin", true) } };
        fake.OnMicRead = (_, _) => FakeReadResult.Block();
        var sink = new RecordingSink();
        using var source = TestSources.CreateMic(fake);

        source.Start(sink);
        Assert.True(WaitFor.Until(() => File.Exists(_path) && File.ReadAllText(_path).Contains("first callback")));
        source.Stop();
        source.Dispose();

        string log = File.ReadAllText(_path);
        Assert.Contains("Start enter", log);
        Assert.Contains("Start return", log);
        Assert.Contains("MicStart enter", log);
        Assert.Contains("MicStart return", log);
        Assert.Contains("first callback", log);
    }

    [Fact]
    public void Tap_first_callback_is_logged_once_per_native_session()
    {
        MacDiagnostics.ConfigureForTests(_path);
        var fake = new FakeMacNative { OnTapRead = (_, _) => FakeReadResult.Block() };
        var sink = new RecordingSink();
        using var source = TestSources.CreateTap(fake);

        source.Start(sink);
        Assert.True(WaitFor.Until(() => File.Exists(_path) && CountOccurrences(File.ReadAllText(_path), "first callback") == 1));
        fake.OutputUid = "airpods";
        Assert.True(WaitFor.Until(() => fake.Snapshot().Length >= 2 && fake.Snapshot()[1].StartCalls >= 1, 6000));
        Assert.True(WaitFor.Until(() => CountOccurrences(File.ReadAllText(_path), "first callback") == 2, 3000));
        source.Stop();
        source.Dispose();

        Assert.Equal(2, CountOccurrences(File.ReadAllText(_path), "first callback"));
    }

    [Fact]
    public void Microphone_first_callback_is_logged_once_per_native_session()
    {
        MacDiagnostics.ConfigureForTests(_path);
        var fake = new FakeMacNative { InputDevices = new[] { TestSources.Device(1, "builtin", true) } };
        fake.OnMicRead = (_, _) => FakeReadResult.Block();
        var sink = new RecordingSink();
        using var source = TestSources.CreateMic(fake);

        source.Start(sink);
        Assert.True(WaitFor.Until(() => File.Exists(_path) && CountOccurrences(File.ReadAllText(_path), "first callback") == 1));
        fake.MicReadFailuresRemaining = 1;
        Assert.True(WaitFor.Until(() => fake.Snapshot().Length >= 2 && fake.Snapshot()[1].StartCalls >= 1, 6000));
        Assert.True(WaitFor.Until(() => CountOccurrences(File.ReadAllText(_path), "first callback") == 2, 3000));
        source.Stop();
        source.Dispose();

        Assert.Equal(2, CountOccurrences(File.ReadAllText(_path), "first callback"));
    }

    [Fact]
    public void Unwritable_log_path_never_throws()
    {
        MacDiagnostics.ConfigureForTests(Path.Combine(Path.GetTempPath(), $"sar-missing-{Guid.NewGuid():N}", "x.log"));
        MacDiagnostics.Log("test", "message");
        MacDiagnostics.ConfigureForTests(null);
        Assert.False(MacDiagnostics.Enabled);
    }

    private static int CountOccurrences(string text, string value)
    {
        int count = 0;
        int index = 0;
        while ((index = text.IndexOf(value, index, StringComparison.Ordinal)) >= 0)
        {
            count++;
            index += value.Length;
        }
        return count;
    }
}
