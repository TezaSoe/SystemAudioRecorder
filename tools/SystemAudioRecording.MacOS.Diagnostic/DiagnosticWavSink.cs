using System.Buffers.Binary;
using System.Text;
using TezaSoe.SystemAudioRecording.Core.Audio;

namespace SystemAudioRecording.MacOS.Diagnostic;

internal readonly record struct SinkStats(
    long Frames,
    long GapFrames,
    int SampleRate,
    int Channels,
    float Peak,
    double Rms,
    long NonSilentFrames)
{
    public double DurationSeconds => SampleRate > 0 ? Frames / (double)SampleRate : 0;

    public double NonSilentPercent => Frames > 0 ? 100.0 * NonSilentFrames / Frames : 0;

    public string PeakDbfs => Peak <= 0 ? "-inf dBFS" : $"{20 * Math.Log10(Peak):0.0} dBFS (RMS {20 * Math.Log10(Math.Max(Rms, 1e-9)):0.0} dBFS)";
}

/// <summary>Minimal 16-bit PCM stereo WAV sink used only by the diagnostic tool.</summary>
internal sealed class DiagnosticWavSink : IAudioSink, IDisposable
{
    private const int HeaderBytes = 44;
    private readonly FileStream _stream;
    private int _channels;
    private int _sampleRate;
    private readonly byte[] _buffer = new byte[64 * 1024];
    private long _frames;
    private long _gapFrames;
    private long _nonSilentFrames;
    private double _sumSquares;
    private double _sampleCount;
    private float _peak;
    private long _expectedFrame = -1;
    private long _dataBytes;
    private bool _finished;

    public DiagnosticWavSink(string path)
    {
        _stream = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.Read);
        _stream.Write(new byte[HeaderBytes]);
    }

    public long DroppedFrames { get; private set; }

    public SinkStats Stats => new(_frames, _gapFrames, _sampleRate, _channels, _peak, _sampleCount > 0 ? Math.Sqrt(_sumSquares / _sampleCount) : 0, _nonSilentFrames);

    public bool Write(ReadOnlySpan<float> interleavedSamples, long firstFrame, long startTimestampTicks, int sampleRate, int channels)
    {
        if (_finished || channels <= 0)
            return false;
        if (_sampleRate == 0)
            _sampleRate = sampleRate;
        if (_channels == 0)
            _channels = channels;
        if (_expectedFrame >= 0 && firstFrame > _expectedFrame + 1)
        {
            long gap = firstFrame - _expectedFrame - 1;
            _gapFrames += gap;
            WriteSilence(gap);
        }
        _expectedFrame = firstFrame + interleavedSamples.Length / channels - 1;

        int framesInBlock = interleavedSamples.Length / channels;
        for (int i = 0; i < framesInBlock; i++)
        {
            bool nonSilent = false;
            for (int c = 0; c < channels; c++)
            {
                float value = interleavedSamples[i * channels + c];
                if (MathF.Abs(value) > 1e-6f)
                    nonSilent = true;
            }
            if (nonSilent)
                _nonSilentFrames++;
        }

        int totalSamples = interleavedSamples.Length;
        int sampleIndex = 0;
        while (sampleIndex < totalSamples)
        {
            int chunkSamples = Math.Min(totalSamples - sampleIndex, _buffer.Length / 2);
            for (int j = 0; j < chunkSamples; j++)
            {
                float value = interleavedSamples[sampleIndex + j];
                float clamped = float.IsFinite(value) ? Math.Clamp(value, -1f, 1f) : 0f;
                float abs = MathF.Abs(clamped);
                if (abs > _peak)
                    _peak = abs;
                _sumSquares += (double)clamped * clamped;
                _sampleCount++;
                short pcm = (short)Math.Round(clamped * short.MaxValue);
                BinaryPrimitives.WriteInt16LittleEndian(_buffer.AsSpan(j * 2, 2), pcm);
            }
            _stream.Write(_buffer, 0, chunkSamples * 2);
            _dataBytes += chunkSamples * 2;
            sampleIndex += chunkSamples;
        }
        _frames += framesInBlock;
        return true;
    }

    public void Finish()
    {
        if (_finished)
            return;
        _finished = true;
        long limit = uint.MaxValue - 36;
        long dataBytes = Math.Min(_dataBytes, limit);
        _stream.Flush();
        _stream.Position = 0;
        _stream.Write(BuildHeader(_channels > 0 ? _channels : 2, _sampleRate > 0 ? _sampleRate : 48000, dataBytes));
        _stream.Flush();
    }

    public void Dispose()
    {
        if (!_finished)
            Finish();
        _stream.Dispose();
    }

    private void WriteSilence(long frames)
    {
        long totalSamples = frames * _channels;
        int zeroBytes = (int)Math.Min(totalSamples * 2, 4096);
        Array.Clear(_buffer, 0, zeroBytes);
        long remaining = totalSamples * 2;
        while (remaining > 0)
        {
            int chunk = (int)Math.Min(remaining, zeroBytes);
            _stream.Write(_buffer, 0, chunk);
            _dataBytes += chunk;
            remaining -= chunk;
        }
    }

    private static byte[] BuildHeader(int channels, int sampleRate, long dataBytes)
    {
        byte[] header = new byte[HeaderBytes];
        int byteRate = sampleRate * channels * 2;
        Encoding.ASCII.GetBytes("RIFF").CopyTo(header, 0);
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(4, 4), (uint)(36 + dataBytes));
        Encoding.ASCII.GetBytes("WAVE").CopyTo(header, 8);
        Encoding.ASCII.GetBytes("fmt ").CopyTo(header, 12);
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(16, 4), 16);
        BinaryPrimitives.WriteUInt16LittleEndian(header.AsSpan(20, 2), 1); // PCM
        BinaryPrimitives.WriteUInt16LittleEndian(header.AsSpan(22, 2), (ushort)channels);
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(24, 4), (uint)sampleRate);
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(28, 4), (uint)byteRate);
        BinaryPrimitives.WriteUInt16LittleEndian(header.AsSpan(32, 2), (ushort)(channels * 2));
        BinaryPrimitives.WriteUInt16LittleEndian(header.AsSpan(34, 2), 16);
        Encoding.ASCII.GetBytes("data").CopyTo(header, 36);
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(40, 4), (uint)dataBytes);
        return header;
    }
}
