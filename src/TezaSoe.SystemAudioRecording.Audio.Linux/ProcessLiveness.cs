namespace TezaSoe.SystemAudioRecording.Audio.Linux;

/// <summary>Checks whether a process id taken from the sound server still names a running process.</summary>
public static class ProcessLiveness
{
    public static bool IsAlive(int processId)
    {
        if (processId <= 0)
            return false;
        try
        {
            string statPath = $"/proc/{processId}/stat";
            if (!File.Exists(statPath))
                return false;
            string stat = File.ReadAllText(statPath);
            int close = stat.LastIndexOf(')');
            if (close < 0 || close + 2 >= stat.Length)
                return true;
            char state = stat[close + 2];
            return state is not ('Z' or 'X' or 'x');
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return true;
        }
    }

    public static bool AnyAlive(IEnumerable<int> processIds)
    {
        foreach (int pid in processIds)
        {
            if (IsAlive(pid))
                return true;
        }

        return false;
    }
}
