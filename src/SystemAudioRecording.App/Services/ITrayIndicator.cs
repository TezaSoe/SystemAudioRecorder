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
    private NativeMenuItem? _statusItem;
    private Action? _onShowWindow;
    private Action? _onStopRecording;
    private Action? _onQuit;
    private bool _attached;
    private static bool? _linuxTrayAvailable;

    public AvaloniaTrayIndicator(Application application)
    {
        _application = application;
    }

    // A failed ShowRecording call is retried on the next update rather than permanently hiding the indicator.
    public bool IsAvailable => TrayAvailableOnThisDesktop();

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
        _onShowWindow = onShowWindow;
        _onStopRecording = onStopRecording;
        _onQuit = onQuit;
        try
        {
            if (_icon is null || !_attached)
                CreateIcon(statusText);
            else
                UpdateIcon(statusText);
        }
        catch (Exception)
        {
            DisposeIcon();
            throw;
        }
    }

    private void CreateIcon(string statusText)
    {
        // The menu must exist before the tray icon is attached: on macOS the status item takes its
        // native menu during attach, and an icon attached with no menu can fail to appear.
        var statusItem = new NativeMenuItem(statusText) { IsEnabled = false };
        var showItem = new NativeMenuItem("Show window");
        showItem.Click += (_, _) => _onShowWindow?.Invoke();
        var stopItem = new NativeMenuItem("Stop recording");
        stopItem.Click += (_, _) => _onStopRecording?.Invoke();
        var quitItem = new NativeMenuItem("Quit");
        quitItem.Click += (_, _) => _onQuit?.Invoke();
        var menu = new NativeMenu();
        menu.Items.Add(statusItem);
        menu.Items.Add(new NativeMenuItemSeparator());
        menu.Items.Add(showItem);
        menu.Items.Add(stopItem);
        menu.Items.Add(quitItem);

        var icon = new TrayIcon
        {
            Icon = LoadIcon(),
            ToolTipText = statusText,
            Menu = menu,
            IsVisible = true,
        };
        // macOS status items open their menu on click; TrayIcon.Clicked is not raised there.
        if (!OperatingSystem.IsMacOS())
            icon.Clicked += (_, _) => _onShowWindow?.Invoke();

        try
        {
            TrayIcon.SetIcons(_application, new TrayIcons { icon });
            _icon = icon;
            _statusItem = statusItem;
            _attached = true;
        }
        catch
        {
            try { icon.Dispose(); } catch { }
            throw;
        }
    }

    private void UpdateIcon(string statusText)
    {
        if (_icon is null)
            return;
        _icon.ToolTipText = statusText;
        if (_statusItem is not null)
            _statusItem.Header = statusText;
        _icon.IsVisible = true;
    }

    public void UpdateRecording(string statusText)
    {
        if (_icon is null || !_attached)
            return;
        _icon.ToolTipText = statusText;
        if (_statusItem is not null)
            _statusItem.Header = statusText;
    }

    public void Hide()
    {
        if (_icon is not null)
            _icon.IsVisible = false;
    }

    private void DisposeIcon()
    {
        if (_icon is not null)
        {
            try { _icon.Dispose(); } catch { }
            _icon = null;
        }
        _statusItem = null;
        _attached = false;
    }

    private static WindowIcon LoadIcon()
    {
        try
        {
            using var stream = AssetLoader.Open(new Uri("avares://SystemAudioRecording/Assets/tray-recording.png"));
            return new WindowIcon(stream);
        }
        catch
        {
            using var bitmap = new RenderTargetBitmap(new PixelSize(16, 16));
            return new WindowIcon(bitmap);
        }
    }
}
