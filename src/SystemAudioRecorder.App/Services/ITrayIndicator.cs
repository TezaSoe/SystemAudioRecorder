using Avalonia;
using Avalonia.Controls;
using Avalonia.Media.Imaging;
using Avalonia.Platform;

namespace SystemAudioRecorder.App.Services;

public sealed record TrayMenuActions(
    Action ShowWindow,
    Action StopRecording,
    Action Quit,
    Action StopAndShowWindow,
    Action StopAndQuit);

public interface ITrayIndicator
{
    bool IsAvailable { get; }
    bool IsVisible { get; }
    void ShowRecording(string statusText, TrayMenuActions actions, bool windowVisible);
    void UpdateRecording(string statusText, bool windowVisible);
    void Hide();
}

// One NativeMenu object is created before the tray icon is attached and is never replaced.
// Later menu changes rewrite its Items collection in place, which raises NativeMenu.NeedsUpdate so
// the already-attached native menu (the macOS status item, the Linux status notifier) picks them up.
internal sealed class TrayMenu
{
    private readonly NativeMenu _menu = new();
    private readonly NativeMenuItem _statusItem;
    private readonly NativeMenuItem _showItem;
    private readonly NativeMenuItem _stopRecordingItem;
    private readonly NativeMenuItem _quitItem;
    private readonly NativeMenuItem _stopAndShowItem;
    private readonly NativeMenuItem _stopAndQuitItem;
    private readonly NativeMenuItemSeparator _separator = new();
    private bool? _windowVisible;

    internal TrayMenu(string statusText, TrayMenuActions actions)
    {
        _statusItem = new NativeMenuItem(statusText) { IsEnabled = false };
        _showItem = new NativeMenuItem("Show window");
        _showItem.Click += (_, _) => actions.ShowWindow();
        _stopRecordingItem = new NativeMenuItem("Stop recording");
        _stopRecordingItem.Click += (_, _) => actions.StopRecording();
        _quitItem = new NativeMenuItem("Quit");
        _quitItem.Click += (_, _) => actions.Quit();
        _stopAndShowItem = new NativeMenuItem("Stop and show window");
        _stopAndShowItem.Click += (_, _) => actions.StopAndShowWindow();
        _stopAndQuitItem = new NativeMenuItem("Stop and quit");
        _stopAndQuitItem.Click += (_, _) => actions.StopAndQuit();
    }

    internal NativeMenu Menu => _menu;

    internal void SetStatus(string statusText)
    {
        if (_statusItem.Header?.ToString() != statusText)
            _statusItem.Header = statusText;
    }

    internal void SetWindowVisible(bool windowVisible)
    {
        if (_windowVisible == windowVisible)
            return;
        _windowVisible = windowVisible;
        _menu.Items.Clear();
        _menu.Items.Add(_statusItem);
        _menu.Items.Add(_separator);
        _menu.Items.Add(_showItem);
        if (windowVisible)
        {
            _menu.Items.Add(_stopRecordingItem);
            _menu.Items.Add(_quitItem);
        }
        else
        {
            _menu.Items.Add(_stopAndShowItem);
            _menu.Items.Add(_stopAndQuitItem);
        }
    }
}

public sealed class AvaloniaTrayIndicator : ITrayIndicator
{
    private readonly Application _application;
    private TrayIcon? _icon;
    private TrayMenu? _trayMenu;
    private TrayMenuActions? _actions;
    private bool _attached;
    private bool _windowVisible = true;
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

    public void ShowRecording(string statusText, TrayMenuActions actions, bool windowVisible)
    {
        _actions = actions;
        _windowVisible = windowVisible;
        try
        {
            if (_icon is null || !_attached || _trayMenu is null)
                CreateIcon(statusText);
            else
            {
                _trayMenu.SetStatus(statusText);
                _trayMenu.SetWindowVisible(windowVisible);
                UpdateIcon(statusText);
            }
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
        TrayMenu trayMenu = new(statusText, _actions ?? throw new InvalidOperationException("Tray actions are not set."));
        trayMenu.SetWindowVisible(_windowVisible);
        var icon = new TrayIcon
        {
            Icon = LoadIcon(),
            ToolTipText = statusText,
            Menu = trayMenu.Menu,
            IsVisible = true,
        };
        // macOS status items open their menu on click; TrayIcon.Clicked is not raised there.
        if (!OperatingSystem.IsMacOS())
            icon.Clicked += (_, _) => _actions?.ShowWindow();

        try
        {
            TrayIcon.SetIcons(_application, new TrayIcons { icon });
            _icon = icon;
            _trayMenu = trayMenu;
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
        if (_icon.ToolTipText != statusText)
            _icon.ToolTipText = statusText;
        if (!_icon.IsVisible)
            _icon.IsVisible = true;
    }

    public void UpdateRecording(string statusText, bool windowVisible)
    {
        _windowVisible = windowVisible;
        if (_icon is null || !_attached || _trayMenu is null)
            return;
        _trayMenu.SetStatus(statusText);
        _trayMenu.SetWindowVisible(windowVisible);
        UpdateIcon(statusText);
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
        _trayMenu = null;
        _attached = false;
    }

    private static WindowIcon LoadIcon()
    {
        try
        {
            using var stream = AssetLoader.Open(new Uri("avares://SystemAudioRecorder/Assets/tray-recording.png"));
            return new WindowIcon(stream);
        }
        catch
        {
            using var bitmap = new RenderTargetBitmap(new PixelSize(16, 16));
            return new WindowIcon(bitmap);
        }
    }
}
