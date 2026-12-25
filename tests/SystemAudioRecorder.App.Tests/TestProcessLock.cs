using System.IO;

namespace TezaSoe.SystemAudioRecording.TestSupport;

/// <summary>Holds a machine-wide exclusive lock for the lifetime of a test assembly run.</summary>
public sealed class TestProcessLock : IDisposable
{
    private readonly FileStream _stream;

    public TestProcessLock()
    {
        string path = Path.Combine(Path.GetTempPath(), "SystemAudioRecording.TimedTestAssemblies.lock");
        while (true)
        {
            try
            {
                _stream = new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
                return;
            }
            catch (IOException)
            {
                Thread.Sleep(50);
            }
        }
    }

    public void Dispose() => _stream.Dispose();
}
