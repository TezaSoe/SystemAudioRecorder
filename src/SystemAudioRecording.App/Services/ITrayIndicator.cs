using Avalonia;
using Avalonia.Controls;
using Avalonia.Media.Imaging;
using Avalonia.Platform;

namespace SystemAudioRecording.App.Services;

public interface ITrayIndicator
{
    bool IsAvailable { get; }
    bool IsVisible { get; }
    void ShowRecording(string statusText, Action onShowWindow, Action onStopRecording, Action onQuit);
    void UpdateRecording(string statusText);
    void Hide();
}

public sealed class AvaloniaTrayIndicator : ITrayIndicator
{
    private readonly Application _application;
    private TrayIcon? _icon;
    private bool _showFailed;
    private static bool? _linuxTrayAvailable;

    public AvaloniaTrayIndicator(Application application)
    {
        _application = application;
    }

    public bool IsAvailable => !_showFailed && TrayAvailableOnThisDesktop();

    public bool IsVisible => _icon?.IsVisible == true;

    private static bool TrayAvailableOnThisDesktop()
    {
        if (!OperatingSystem.IsLinux())
            return true;
        if (_linuxTrayAvailable is { } cached)
            return cached;
        bool available;
        try
        {
            string? bus = Environment.GetEnvironmentVariable("DBUS_SESSION_BUS_ADDRESS");
            if (string.IsNullOrEmpty(bus))
            {
                available = false;
            }
            else
            {
                var startInfo = new System.Diagnostics.ProcessStartInfo(
                    "dbus-send",
                    "--session --print-reply --dest=org.freedesktop.DBus /org/freedesktop/DBus org.freedesktop.DBus.NameHasOwner string:org.kde.StatusNotifierWatcher")
                {
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    UseShellExecute = false,
                    CreateNoWindow = true,
                };
                using System.Diagnostics.Process? process = System.Diagnostics.Process.Start(startInfo);
                if (process is null)
                {
                    available = true;
                }
                else
                {
                    string output = process.StandardOutput.ReadToEnd();
                    process.WaitForExit(1500);
                    available = output.Contains("boolean true", StringComparison.OrdinalIgnoreCase);
                }
            }
        }
        catch (Exception)
        {
            available = true;
        }

        _linuxTrayAvailable = available;
        return available;
    }

    public void ShowRecording(string statusText, Action onShowWindow, Action onStopRecording, Action onQuit)
    {
        try
        {
            if (_icon is null)
            {
                _icon = new TrayIcon
                {
                    Icon = LoadIcon(),
                    ToolTipText = statusText,
                    IsVisible = false,
                };
                _icon.Clicked += (_, _) => onShowWindow();
                TrayIcon.SetIcons(_application, new TrayIcons { _icon });
            }

            _icon.Menu = BuildMenu(onShowWindow, onStopRecording, onQuit);
            _icon.ToolTipText = statusText;
            _icon.IsVisible = true;
        }
        catch (Exception)
        {
            _showFailed = true;
            throw;
        }
    }

    public void UpdateRecording(string statusText)
    {
        if (_icon is not null)
            _icon.ToolTipText = statusText;
    }

    public void Hide()
    {
        if (_icon is not null)
            _icon.IsVisible = false;
    }

    private static NativeMenu BuildMenu(Action onShowWindow, Action onStopRecording, Action onQuit)
    {
        var show = new NativeMenuItem("Show window");
        show.Click += (_, _) => onShowWindow();
        var stop = new NativeMenuItem("Stop recording");
        stop.Click += (_, _) => onStopRecording();
        var quit = new NativeMenuItem("Quit");
        quit.Click += (_, _) => onQuit();
        var menu = new NativeMenu();
        menu.Items.Add(show);
        menu.Items.Add(stop);
        menu.Items.Add(new NativeMenuItemSeparator());
        menu.Items.Add(quit);
        return menu;
    }

    private static WindowIcon LoadIcon()
    {
        try
        {
            using Stream stream = AssetLoader.Open(new Uri("avares://SystemAudioRecording/Assets/tray-recording.png"));
            return new WindowIcon(stream);
        }
        catch
        {
            using var bitmap = new RenderTargetBitmap(new PixelSize(16, 16));
            return new WindowIcon(bitmap);
        }
    }
}
