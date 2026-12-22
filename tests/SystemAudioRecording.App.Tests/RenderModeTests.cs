using SystemAudioRecording.App;
using Xunit;

namespace SystemAudioRecording.App.Tests;

public class RenderModeTests
{
    [Theory]
    [InlineData("metal", "Metal")]
    [InlineData("OpenGL", "OpenGl")]
    [InlineData(" software ", "Software")]
    public void Sar_render_selects_the_requested_mode(string value, string expected)
    {
        Assert.Equal(expected, Program.ParseRenderMode(value)?.ToString());
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("direct3d")]
    public void Sar_render_unset_or_unknown_keeps_the_default_mode(string? value)
    {
        Assert.Null(Program.ParseRenderMode(value));
    }
}
