using System.Runtime.InteropServices;
using System.Text.RegularExpressions;

namespace TezaSoe.SystemAudioRecording.Core.Utilities;

public static partial class KnownFolders
{
    private static readonly Guid FolderIdDownloads = new("374DE290-123F-4565-9164-39C4925E467B");

    public static string GetDownloadsFolder()
    {
        if (OperatingSystem.IsWindows())
            return GetWindowsDownloads();
        if (OperatingSystem.IsMacOS())
            return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads");
        return ResolveLinuxDownloads(
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            Environment.GetEnvironmentVariable("XDG_CONFIG_HOME"));
    }

    /// <summary>Resolves XDG_DOWNLOAD_DIR relative to a home directory; falls back to ~/Downloads.</summary>
    public static string ResolveLinuxDownloads(string home, string? xdgConfigHome)
    {
        if (string.IsNullOrWhiteSpace(home))
            home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        string fallback = Path.Combine(home, "Downloads");
        string configRoot = string.IsNullOrWhiteSpace(xdgConfigHome) ? Path.Combine(home, ".config") : xdgConfigHome;
        string userDirs = Path.Combine(configRoot, "user-dirs.dirs");
        if (!File.Exists(userDirs))
            return fallback;

        try
        {
            foreach (string rawLine in File.ReadLines(userDirs))
            {
                string line = rawLine.Trim();
                if (line.StartsWith('#'))
                    continue;
                Match match = XdgDownloadRegex().Match(line);
                if (!match.Success)
                    continue;

                string value = match.Groups[1].Value
                    .Replace("${HOME}", home)
                    .Replace("$HOME", home);
                value = value.Trim('"');
                if (!Path.IsPathRooted(value))
                    value = Path.Combine(home, value);
                return Path.GetFullPath(value);
            }
        }
        catch (IOException)
        {
            // An unreadable user-dirs.dirs is equivalent to an unset value.
        }
        catch (UnauthorizedAccessException)
        {
        }

        return fallback;
    }

    private static string GetWindowsDownloads()
    {
        if (SHGetKnownFolderPath(FolderIdDownloads, 0, IntPtr.Zero, out IntPtr pathPointer) == 0 && pathPointer != IntPtr.Zero)
        {
            try
            {
                string? path = Marshal.PtrToStringUni(pathPointer);
                if (!string.IsNullOrWhiteSpace(path))
                    return path;
            }
            finally
            {
                Marshal.FreeCoTaskMem(pathPointer);
            }
        }

        return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads");
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern int SHGetKnownFolderPath([MarshalAs(UnmanagedType.LPStruct)] Guid rfid, uint dwFlags, IntPtr hToken, out IntPtr ppszPath);

    [GeneratedRegex("^XDG_DOWNLOAD_DIR\\s*=\\s*(\".*\"|\\S+)\\s*$")]
    private static partial Regex XdgDownloadRegex();
}
