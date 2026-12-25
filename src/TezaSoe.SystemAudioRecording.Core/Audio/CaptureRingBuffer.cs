using System.Runtime.CompilerServices;
using TezaSoe.SystemAudioRecording.Core.Models;

namespace TezaSoe.SystemAudioRecording.Core.Audio;

public readonly record struct CaptureBlockInfo(
    long FirstFrame,
    long TimestampTicks,
    int SampleRate,
    int Channels,
    int FrameCount,
    int FloatOffset);

/// <summary>
/// Lock-free single-producer/single-consumer ring buffer. The audio callback only copies samples and
/// publishes a small descriptor; the worker thread drains it, so callbacks never allocate, log or touch disk.
/// </summary>
public sealed class CaptureRingBuffer : IAudioSink
{
    private readonly float[] _samples;
    private readonly CaptureBlockInfo[] _blocks;
    private readonly int _sampleMask;
    private readonly int _sampleCapacity;
    private readonly int _blockMask;
    private readonly int _blockCapacity;
    private long _writeSamples;
    private long _readSamples;
    private long _writeBlocks;
    private long _readBlocks;
    private long _droppedFrames;

    public CaptureRingBuffer(int sampleCapacityFloats, int blockCapacity = 1024)
    {
        if (sampleCapacityFloats < 256 || (sampleCapacityFloats & (sampleCapacityFloats - 1)) != 0)
            throw new ArgumentOutOfRangeException(nameof(sampleCapacityFloats), "Capacity must be a power of two and at least 256.");
        if (blockCapacity < 2 || (blockCapacity & (blockCapacity - 1)) != 0)
            throw new ArgumentOutOfRangeException(nameof(blockCapacity), "Block capacity must be a power of two and at least 2.");
        _samples = new float[sampleCapacityFloats];
        _sampleMask = sampleCapacityFloats - 1;
        _sampleCapacity = sampleCapacityFloats;
        _blocks = new CaptureBlockInfo[blockCapacity];
        _blockMask = blockCapacity - 1;
        _blockCapacity = blockCapacity;
    }

    public int SampleCapacity => _sampleCapacity;
    public int BlockCapacity => _blockCapacity;
    public long DroppedFrames => Interlocked.Read(ref _droppedFrames);
    public int BufferedBlocks => (int)(Interlocked.Read(ref _writeBlocks) - Interlocked.Read(ref _readBlocks));

    public bool Write(ReadOnlySpan<float> interleavedSamples, long firstFrame, long startTimestampTicks, int sampleRate, int channels)
    {
        if (channels is < 1 or > 2 || sampleRate < 8_000 || sampleRate > 384_000)
            return false;

        int frameCount = interleavedSamples.Length / channels;
        int sampleCount = frameCount * channels;
        if (sampleCount == 0)
            return true;

        long writeBlock = Volatile.Read(ref _writeBlocks);
        long readBlock = Volatile.Read(ref _readBlocks);
        long writeSample = Volatile.Read(ref _writeSamples);
        long readSample = Volatile.Read(ref _readSamples);

        if (writeBlock - readBlock >= _blockCapacity || writeSample - readSample + sampleCount > _sampleCapacity)
        {
            Interlocked.Add(ref _droppedFrames, frameCount);
            return false;
        }

        int start = (int)(writeSample & _sampleMask);
        int firstPart = Math.Min(sampleCount, _sampleCapacity - start);
        interleavedSamples[..firstPart].CopyTo(_samples.AsSpan(start, firstPart));
        if (firstPart < sampleCount)
            interleavedSamples[firstPart..sampleCount].CopyTo(_samples.AsSpan(0, sampleCount - firstPart));

        _blocks[(int)(writeBlock & _blockMask)] = new CaptureBlockInfo(
            firstFrame, startTimestampTicks, sampleRate, channels, frameCount, (int)writeSample);

        Volatile.Write(ref _writeSamples, writeSample + sampleCount);
        Volatile.Write(ref _writeBlocks, writeBlock + 1);
        return true;
    }

    /// <summary>Copies the oldest block into destination and advances the read cursor.</summary>
    public bool TryRead(Span<float> destination, out CaptureBlockInfo block)
    {
        long readBlock = Volatile.Read(ref _readBlocks);
        long writeBlock = Volatile.Read(ref _writeBlocks);
        if (readBlock == writeBlock)
        {
            block = default;
            return false;
        }

        block = _blocks[(int)(readBlock & _blockMask)];
        int sampleCount = block.FrameCount * block.Channels;
        if (destination.Length < sampleCount)
        {
            block = default;
            return false;
        }

        long readSample = Volatile.Read(ref _readSamples);
        int start = (int)(readSample & _sampleMask);
        int firstPart = Math.Min(sampleCount, _sampleCapacity - start);
        _samples.AsSpan(start, firstPart).CopyTo(destination);
        if (firstPart < sampleCount)
            _samples.AsSpan(0, sampleCount - firstPart).CopyTo(destination[firstPart..]);

        Volatile.Write(ref _readSamples, readSample + sampleCount);
        Volatile.Write(ref _readBlocks, readBlock + 1);
        return true;
    }

    public void Discard()
    {
        Volatile.Write(ref _readSamples, Volatile.Read(ref _writeSamples));
        Volatile.Write(ref _readBlocks, Volatile.Read(ref _writeBlocks));
    }

    public int MaxBlockFloats => _sampleCapacity;
}
