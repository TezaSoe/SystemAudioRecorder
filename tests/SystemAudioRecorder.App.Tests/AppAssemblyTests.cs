using Xunit;

namespace SystemAudioRecorder.App.Tests;

public class AppAssemblyTests
{
    [Fact]
    public void AppAssemblyName_IsStillSystemAudioRecorder()
    {
        System.Reflection.Assembly assembly = typeof(SystemAudioRecorder.App.App).Assembly;
        Assert.Equal("SystemAudioRecorder", assembly.GetName().Name);
    }
}
