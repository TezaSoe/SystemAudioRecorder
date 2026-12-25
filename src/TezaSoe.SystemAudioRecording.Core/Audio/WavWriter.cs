using System.Buffers.Binary;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace TezaSoe.SystemAudioRecording.Core.Audio;

/// <summary>
/// Streaming 48 kHz, 16-bit stereo WAV writer. Files start as RIFF and transparently become RF64 before the
/// 4 GB limit. A 28-byte JUNK chunk is reserved at open so the header can be upgraded in place without rewriting audio.
/// </summary>
public sealed class WavWriter : IAsyncDisposable, IDisposable
{
    public const int HeaderSize = 80;
    public const int DataOffset = 80;
    private const long DefaultRf64Threshold = uint.MaxValue - 80L;

    private readonly FileStream _stream;
    private readonly SafeFileHandle _handle;
    private readonly int _sampleRate;
    private readonly int _channels;
    private readonly long _rf64ThresholdBytes;
    private readonly byte[] _pcmBuffer = new byte[64 * 1024];
    private readonly object _flushGate = new();
    private readonly TimeSpan _disposeWait;
    private long _dataBytes;
    private long _frameCount;
    private bool _rf64;
    private bool _finished;
    private bool _disposed;
    private bool _flushInProgress;
    private bool _closeRequested;

    public WavWriter(
        string tempPath,
        int sampleRate = AppConstants.SampleRate,
        int channels = AppConstants.Channels,
        long? rf64ThresholdBytes = null,
        TimeSpan? disposeWait = null)
    {
        if (sampleRate < 8_000 || sampleRate > 384_000)
            throw new ArgumentOutOfRangeException(nameof(sampleRate));
        if (channels is < 1 or > 2)
            throw new ArgumentOutOfRangeException(nameof(channels));

        TempPath = Path.GetFullPath(tempPath);
        _sampleRate = sampleRate;
        _channels = channels;
        _rf64ThresholdBytes = rf64ThresholdBytes ?? DefaultRf64Threshold;
        _disposeWait = disposeWait ?? TimeSpan.FromMilliseconds(500);
        Directory.CreateDirectory(Path.GetDirectoryName(TempPath)!);
        _stream = new FileStream(TempPath, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.ReadWrite | FileShare.Delete, 128 * 1024, FileOptions.SequentialScan);
        _handle = _stream.SafeFileHandle;
        _stream.Write(new byte[HeaderSize]);
        _stream.Seek(0, SeekOrigin.Begin);
        WriteFinalHeader(_stream, 0, sampleRate, channels, rf64: false, placeholder: true);
        _stream.Seek(0, SeekOrigin.End);
    }

    public string TempPath { get; }
    public long DataBytes => _dataBytes;
    public long FrameCount => _frameCount;
    public bool IsRf64 => _rf64;
    public int SampleRate => _sampleRate;
    public int Channels => _channels;

    public void WriteFrames(ReadOnlySpan<float> interleavedSamples, int frameCount)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_finished)
            throw new InvalidOperationException("The WAV file has already been finalized.");
        if (frameCount < 0 || interleavedSamples.Length < frameCount * _channels)
            throw new ArgumentException("Not enough samples for the declared frame count.", nameof(interleavedSamples));
        if (frameCount == 0)
            return;

        int bytesNeeded = frameCount * _channels * 2;
        if (!_rf64 && _dataBytes + bytesNeeded > _rf64ThresholdBytes)
        {
            _rf64 = true;
            RewriteHeader(placeholder: true);
            _stream.Seek(0, SeekOrigin.End);
        }

        int maxFramesPerChunk = _pcmBuffer.Length / (_channels * 2);
        int frameOffset = 0;
        while (frameOffset < frameCount)
        {
            int chunkFrames = Math.Min(maxFramesPerChunk, frameCount - frameOffset);
            int byteIndex = 0;
            for (int i = 0; i < chunkFrames * _channels; i++)
            {
                float sample = interleavedSamples[frameOffset * _channels + i];
                if (!float.IsFinite(sample))
                    sample = 0;
                float clipped = Math.Clamp(sample, -1f, 1f);
                short pcm = (short)Math.Round(clipped * 32767f, MidpointRounding.AwayFromZero);
                BinaryPrimitives.WriteInt16LittleEndian(_pcmBuffer.AsSpan(byteIndex, 2), pcm);
                byteIndex += 2;
            }

            _stream.Write(_pcmBuffer, 0, byteIndex);
            frameOffset += chunkFrames;
        }

        _dataBytes += bytesNeeded;
        _frameCount += frameCount;
    }

    public void WriteSilence(int frameCount)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (frameCount <= 0)
            return;

        int maxFramesPerChunk = _pcmBuffer.Length / (_channels * 2);
        while (frameCount > 0)
        {
            int chunk = Math.Min(frameCount, maxFramesPerChunk);
            WriteFrames(new float[chunk * _channels], chunk);
            frameCount -= chunk;
        }
    }

    /// <summary>Finalizes sizes and flushes to disk. Until this call the header deliberately has placeholder sizes.</summary>
    public void Finish()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_finished)
            return;

        _stream.Flush();
        _stream.Seek(0, SeekOrigin.Begin);
        WriteFinalHeader(_stream, _dataBytes, _sampleRate, _channels, _rf64, placeholder: false);
        _stream.Seek(0, SeekOrigin.End);
        _stream.Flush();
        _stream.Flush(flushToDisk: true);
        _finished = true;
    }

    public Task FinishAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        Finish();
        return Task.CompletedTask;
    }

    /// <summary>Empties the FileStream buffer into the operating system without waiting for the drive.</summary>
    public void FlushToOs()
    {
        lock (_flushGate)
        {
            if (_disposed || _closeRequested)
                return;
        }
        _stream.Flush();
    }

    /// <summary>
    /// Runs the slow flush to disk on the calling thread while holding the handle open.
    /// Returns false when the file is closing or another flush already uses the handle.
    /// </summary>
    public bool TryFlushToDisk(Action<DiskFlushTarget> flush)
    {
        lock (_flushGate)
        {
            if (_disposed || _closeRequested || _flushInProgress)
                return false;
            _flushInProgress = true;
        }

        bool disposeStream = false;
        try
        {
            flush(new DiskFlushTarget(TempPath, _handle));
        }
        finally
        {
            lock (_flushGate)
            {
                _flushInProgress = false;
                Monitor.PulseAll(_flushGate);
                if (_closeRequested)
                {
                    _closeRequested = false;
                    _disposed = true;
                    disposeStream = true;
                }
            }
            if (disposeStream)
                ReleaseStream();
        }
        return true;
    }

    private void ReleaseStream()
    {
        try
        {
            _stream.Dispose();
        }
        catch
        {
            // The drive may already be gone; the file handle must still be released.
        }
    }

    private void RewriteHeader(bool placeholder)
    {
        long end = _stream.Position;
        _stream.Seek(0, SeekOrigin.Begin);
        WriteFinalHeader(_stream, _dataBytes, _sampleRate, _channels, _rf64, placeholder);
        _stream.Seek(end, SeekOrigin.Begin);
    }

    public static void WriteFinalHeader(Stream stream, long dataBytes, int sampleRate, int channels, bool rf64, bool placeholder = false)
    {
        int bytesPerFrame = channels * 2;
        long normalizedDataBytes = dataBytes - dataBytes % bytesPerFrame;
        bool useRf64 = rf64 || normalizedDataBytes + HeaderSize > uint.MaxValue - 8;
        long riffSize = 72 + normalizedDataBytes;

        Span<byte> header = stackalloc byte[HeaderSize];
        header.Clear();
        WriteAscii(header, 0, useRf64 ? "RF64" : "RIFF");
        BinaryPrimitives.WriteUInt32LittleEndian(header[4..], useRf64 || placeholder ? uint.MaxValue : checked((uint)riffSize));
        WriteAscii(header, 8, "WAVE");

        WriteAscii(header, 12, "fmt ");
        BinaryPrimitives.WriteUInt32LittleEndian(header[16..], 16);
        BinaryPrimitives.WriteUInt16LittleEndian(header[20..], 1); // PCM
        BinaryPrimitives.WriteUInt16LittleEndian(header[22..], checked((ushort)channels));
        BinaryPrimitives.WriteUInt32LittleEndian(header[24..], checked((uint)sampleRate));
        BinaryPrimitives.WriteUInt32LittleEndian(header[28..], checked((uint)(sampleRate * bytesPerFrame)));
        BinaryPrimitives.WriteUInt16LittleEndian(header[32..], checked((ushort)bytesPerFrame));
        BinaryPrimitives.WriteUInt16LittleEndian(header[34..], 16);

        if (useRf64)
        {
            WriteAscii(header, 36, "ds64");
            BinaryPrimitives.WriteUInt32LittleEndian(header[40..], 28);
            BinaryPrimitives.WriteUInt64LittleEndian(header[44..], checked((ulong)riffSize));
            BinaryPrimitives.WriteUInt64LittleEndian(header[52..], checked((ulong)normalizedDataBytes));
            BinaryPrimitives.WriteUInt64LittleEndian(header[60..], checked((ulong)(normalizedDataBytes / bytesPerFrame)));
            BinaryPrimitives.WriteUInt32LittleEndian(header[68..], 0);
        }
        else
        {
            WriteAscii(header, 36, "JUNK");
            BinaryPrimitives.WriteUInt32LittleEndian(header[40..], 28);
        }

        WriteAscii(header, 72, "data");
        BinaryPrimitives.WriteUInt32LittleEndian(header[76..], useRf64 || placeholder ? uint.MaxValue : checked((uint)normalizedDataBytes));
        stream.Write(header);
    }

    private static void WriteAscii(Span<byte> destination, int offset, string text) =>
        Encoding.ASCII.GetBytes(text, destination[offset..]);

    public void Dispose()
    {
        lock (_flushGate)
        {
            if (_disposed || _closeRequested)
                return;
            _closeRequested = true;
            if (_flushInProgress)
            {
                long deadline = Environment.TickCount64 + (long)Math.Max(0, _disposeWait.TotalMilliseconds);
                while (_flushInProgress)
                {
                    long remaining = deadline - Environment.TickCount64;
                    if (remaining <= 0)
                        return;
                    Monitor.Wait(_flushGate, (int)Math.Min(remaining, int.MaxValue));
                }
            }
            if (_disposed)
                return;
            _closeRequested = false;
            _disposed = true;
        }

        // A header is only finalized by Finish. Disposing early leaves placeholder sizes so recovery can run.
        try
        {
            _stream.Flush();
        }
        finally
        {
            _stream.Dispose();
        }
    }

    public ValueTask DisposeAsync()
    {
        Dispose();
        return ValueTask.CompletedTask;
    }
}
