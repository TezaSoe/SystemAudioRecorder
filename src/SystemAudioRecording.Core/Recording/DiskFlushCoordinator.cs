using SystemAudioRecording.Core.Audio;

namespace SystemAudioRecording.Core.Recording;

/// <summary>
/// Runs disk flushes on one dedicated background thread. Requests are dropped while a flush is active,
/// so a slow or hung drive never queues work or blocks the recording worker.
/// </summary>
internal sealed class DiskFlushCoordinator
{
    private readonly Action<DiskFlushTarget> _flush;
    private readonly AutoResetEvent _signal = new(false);
    private readonly Thread _thread;
    private WavWriter[] _pendingTracks = [];
    private string? _pendingManifest;
    private int _busy;
    private volatile bool _stop;

    public DiskFlushCoordinator(Action<DiskFlushTarget> flush)
    {
        _flush = flush;
        _thread = new Thread(Run)
        {
            IsBackground = true,
            Name = "SystemAudioRecording disk flush",
        };
        _thread.Start();
    }

    public bool TryRequest(IReadOnlyList<WavWriter> tracks, string? manifestPath = null)
    {
        if (Volatile.Read(ref _stop))
            return false;
        if (Interlocked.CompareExchange(ref _busy, 1, 0) != 0)
            return false;

        var snapshot = new WavWriter[tracks.Count];
        for (int i = 0; i < tracks.Count; i++)
            snapshot[i] = tracks[i];
        _pendingTracks = snapshot;
        _pendingManifest = manifestPath;
        _signal.Set();
        return true;
    }

    public void Stop()
    {
        _stop = true;
        _signal.Set();
    }

    private void Run()
    {
        while (true)
        {
            _signal.WaitOne();
            if (_stop)
                return;

            WavWriter[] tracks = _pendingTracks;
            string? manifest = _pendingManifest;
            _pendingTracks = [];
            _pendingManifest = null;

            try
            {
                foreach (WavWriter writer in tracks)
                {
                    if (_stop)
                        return;
                    try
                    {
                        writer.TryFlushToDisk(_flush);
                    }
                    catch
                    {
                        // A failed flush never ends the recording; the normal write path reports drive errors.
                    }
                }

                if (!_stop && manifest is not null)
                    FlushManifest(manifest);
            }
            finally
            {
                Volatile.Write(ref _busy, 0);
            }
        }
    }

    private void FlushManifest(string manifestPath)
    {
        try
        {
            using Microsoft.Win32.SafeHandles.SafeFileHandle handle = File.OpenHandle(
                manifestPath,
                FileMode.Open,
                FileAccess.ReadWrite,
                FileShare.ReadWrite | FileShare.Delete);
            _flush(new DiskFlushTarget(manifestPath, handle, IsManifest: true));
        }
        catch
        {
            // The manifest may already be renamed or deleted during finalization.
        }
    }
}
