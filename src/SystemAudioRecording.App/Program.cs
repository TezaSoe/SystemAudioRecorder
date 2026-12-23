using Avalonia;

namespace SystemAudioRecording.App;

internal static class Program
{
    [STAThread]
    public static void Main(string[] args) =>
        BuildAvaloniaApp().StartWithClassicDesktopLifetime(args);

    public static AppBuilder BuildAvaloniaApp()
    {
        AppBuilder builder = AppBuilder.Configure<App>()
            .UsePlatformDetect()
            .WithInterFont()
            .LogToTrace();

        // Hidden switch for the owner's test build: SAR_RENDER=metal|opengl|software.
        AvaloniaNativeRenderingMode? renderMode = ParseRenderMode(Environment.GetEnvironmentVariable("SAR_RENDER"));
        if (OperatingSystem.IsMacOS() && renderMode is not null)
            builder = builder.With(new AvaloniaNativePlatformOptions { RenderingMode = new[] { renderMode.Value } });

        return builder;
    }

    internal static AvaloniaNativeRenderingMode? ParseRenderMode(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return null;
        return value.Trim().ToLowerInvariant() switch
        {
            "metal" => AvaloniaNativeRenderingMode.Metal,
            "opengl" => AvaloniaNativeRenderingMode.OpenGl,
            "software" => AvaloniaNativeRenderingMode.Software,
            _ => null,
        };
    }
}
