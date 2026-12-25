using TezaSoe.SystemAudioRecording.Audio.MacOS;
using Xunit;

namespace TezaSoe.SystemAudioRecording.Audio.MacOS.Tests;

public class HostTimeConverterTests
{
    [Fact]
    public void IntelTimebase_IsNanoseconds_IdentityAtOneGigahertz()
    {
        var converter = new HostTimeConverter(1, 1, stopwatchFrequency: 1_000_000_000);
        Assert.Equal(1_234_567_890L, converter.ToStopwatchTicks(1_234_567_890UL));
    }

    [Fact]
    public void AppleSiliconTimebase_ConvertsToNanosecondsThenTicks()
    {
        // 24 MHz mach clock with 125/3 ns per tick: 24_000_000 ticks = exactly one second.
        var converter = new HostTimeConverter(125, 3, stopwatchFrequency: 24_000_000);
        Assert.Equal(24_000_000L, converter.ToStopwatchTicks(24_000_000UL));

        // 24 ticks = 1000 ns = 1 microsecond = 24 ticks on a 24 MHz clock.
        Assert.Equal(24L, converter.ToStopwatchTicks(24UL));
        Assert.Equal(1000.0, converter.ToNanoseconds(24UL), precision: 6);
    }

    [Fact]
    public void RoundsToNearestTick()
    {
        var converter = new HostTimeConverter(1, 1, stopwatchFrequency: 1_000_000_000);
        // 0.4 ns rounds down, 0.6 ns cannot be expressed; use 125/3: 1 tick = 41.67 ns.
        var appleSilicon = new HostTimeConverter(125, 3, stopwatchFrequency: 1_000_000_000);
        Assert.Equal(42L, appleSilicon.ToStopwatchTicks(1UL));
        Assert.Equal(42L, appleSilicon.ToStopwatchTicks(1UL));
        Assert.Equal(0L, converter.ToStopwatchTicks(0UL));
    }

    [Fact]
    public void LargeHostTimes_DoNotOverflowAndStayMonotonic()
    {
        var converter = new HostTimeConverter(125, 3, stopwatchFrequency: 24_000_000);
        ulong host = ulong.MaxValue / 4;
        long first = converter.ToStopwatchTicks(host);
        long second = converter.ToStopwatchTicks(host + 24_000_000UL);
        Assert.True(first > 0);
        Assert.True(second > first);
        Assert.Equal(long.MaxValue, converter.ToStopwatchTicks(ulong.MaxValue));
    }

    [Fact]
    public void InvalidTimebase_Throws()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new HostTimeConverter(0, 1));
        Assert.Throws<ArgumentOutOfRangeException>(() => new HostTimeConverter(1, 0));
        Assert.Throws<ArgumentOutOfRangeException>(() => new HostTimeConverter(1, 1, stopwatchFrequency: 0));
    }
}
