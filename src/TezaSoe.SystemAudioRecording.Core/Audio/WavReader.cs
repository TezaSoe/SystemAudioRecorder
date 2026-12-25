using System.Buffers.Binary;
using System.Text;

namespace TezaSoe.SystemAudioRecording.Core.Audio;

/// <summary>Streaming WAV/RF64 reader for PCM 16/24/32-bit and 32-bit float input, converted to stereo float.</summary>
public sealed class WavReader : IDisposable
{
    private readonly FileStream _stream;
    private readonly long _dataOffset;
    private readonly long _dataSize;
    private readonly int _channels;
    private readonly int _bitsPerSample;
    private readonly int _blockAlign;
    private readonly bool _isFloat;
    private readonly byte[] _buffer;
    private long _framesRead;

    public WavReader(string path)
    {
        _stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 64 * 1024, FileOptions.SequentialScan);
        try
        {
            Span<byte> riff = stackalloc byte[12];
            ReadExactly(_stream, riff);
            string riffId = Encoding.ASCII.GetString(riff[..4]);
            if (riffId is not ("RIFF" or "RF64") || Encoding.ASCII.GetString(riff[8..12]) != "WAVE")
                throw new InvalidDataException("Not a WAV or RF64 file.");

            bool rf64 = riffId == "RF64";
            long ds64DataSize = -1;
            int audioFormat = 0;
            bool formatFound = false;
            _dataOffset = -1;
            _dataSize = 0;

            Span<byte> chunkHeader = stackalloc byte[8];
            Span<byte> ds64 = stackalloc byte[28];
            while (_stream.Position + 8 <= _stream.Length)
            {
                ReadExactly(_stream, chunkHeader);
                string chunkId = Encoding.ASCII.GetString(chunkHeader[..4]);
                uint chunkSize32 = BinaryPrimitives.ReadUInt32LittleEndian(chunkHeader[4..]);
                long chunkStart = _stream.Position;

                if (chunkId == "ds64")
                {
                    ReadExactly(_stream, ds64);
                    ds64DataSize = (long)BinaryPrimitives.ReadUInt64LittleEndian(ds64[8..]);
                    _stream.Seek(chunkStart + chunkSize32, SeekOrigin.Begin);
                }
                else if (chunkId == "fmt ")
                {
                    if (chunkSize32 < 16)
                        throw new InvalidDataException("The fmt chunk is too short.");
                    byte[] fmt = new byte[chunkSize32];
                    ReadExactly(_stream, fmt);
                    audioFormat = BinaryPrimitives.ReadUInt16LittleEndian(fmt.AsSpan(0, 2));
                    _channels = BinaryPrimitives.ReadUInt16LittleEndian(fmt.AsSpan(2, 2));
                    SampleRate = (int)BinaryPrimitives.ReadUInt32LittleEndian(fmt.AsSpan(4, 4));
                    _blockAlign = BinaryPrimitives.ReadUInt16LittleEndian(fmt.AsSpan(12, 2));
                    _bitsPerSample = BinaryPrimitives.ReadUInt16LittleEndian(fmt.AsSpan(14, 2));
                    if (audioFormat == 0xFFFE && fmt.Length >= 26)
                        audioFormat = BinaryPrimitives.ReadUInt16LittleEndian(fmt.AsSpan(24, 2));
                    _isFloat = audioFormat == 3;
                    if (audioFormat is not (1 or 3) || _channels is < 1 or > 2 || _bitsPerSample is not (16 or 24 or 32))
                        throw new InvalidDataException($"Unsupported WAV format (tag {audioFormat}, {_bitsPerSample}-bit, {_channels} channels).");
                    if (_blockAlign <= 0)
                        _blockAlign = _channels * (_bitsPerSample / 8);
                    formatFound = true;
                    _stream.Seek(chunkStart + chunkSize32 + (chunkSize32 & 1), SeekOrigin.Begin);
                }
                else if (chunkId == "data")
                {
                    _dataOffset = _stream.Position;
                    long available = _stream.Length - _dataOffset;
                    long declared = rf64 && ds64DataSize >= 0 ? ds64DataSize : chunkSize32;
                    if (declared == uint.MaxValue || declared > available)
                        declared = available; // unfinalized or crashed recording
                    _dataSize = Math.Min(declared, available);
                    break;
                }
                else
                {
                    _stream.Seek(chunkStart + chunkSize32 + (chunkSize32 & 1), SeekOrigin.Begin);
                }
            }

            if (!formatFound || _dataOffset < 0)
                throw new InvalidDataException("The WAV file does not contain both fmt and data chunks.");
            if (_blockAlign <= 0)
                throw new InvalidDataException("Invalid WAV block alignment.");

            FrameCount = _dataSize / _blockAlign;
            _stream.Seek(_dataOffset, SeekOrigin.Begin);
            _buffer = new byte[Math.Max(_blockAlign, Math.Min(256 * 1024, Math.Max(_blockAlign, 48_000 * _blockAlign)))];
        }
        catch
        {
            _stream.Dispose();
            throw;
        }
    }

    public int SampleRate { get; }
    public int Channels => _channels;
    public long FrameCount { get; }
    public long FramesRead => _framesRead;
    public TimeSpan Duration => TimeSpan.FromSeconds(FrameCount / (double)SampleRate);
    public bool IsFloat => _isFloat;
    public int BitsPerSample => _bitsPerSample;
    public double DurationSeconds => FrameCount / (double)SampleRate;

    /// <summary>Reads up to maxFrames stereo frames. Interleaved output is normalized to float [-1, 1].</summary>
    public int ReadFrames(Span<float> stereoDestination, int maxFrames)
    {
        int remaining = (int)Math.Min(maxFrames, FrameCount - _framesRead);
        int capacityFrames = stereoDestination.Length / 2;
        int framesRequested = Math.Min(remaining, capacityFrames);
        if (framesRequested <= 0)
            return 0;

        int bytesPerFrame = _blockAlign;
        int maxBufferFrames = _buffer.Length / bytesPerFrame;
        int totalRead = 0;
        while (totalRead < framesRequested)
        {
            int chunkFrames = Math.Min(framesRequested - totalRead, maxBufferFrames);
            int bytesWanted = chunkFrames * bytesPerFrame;
            int bytesRead = 0;
            while (bytesRead < bytesWanted)
            {
                int n = _stream.Read(_buffer, bytesRead, bytesWanted - bytesRead);
                if (n == 0)
                    break;
                bytesRead += n;
            }

            int completeFrames = bytesRead / bytesPerFrame;
            if (completeFrames == 0)
                break;

            DecodeFrames(_buffer.AsSpan(0, completeFrames * bytesPerFrame), completeFrames, stereoDestination[(totalRead * 2)..]);
            totalRead += completeFrames;
            _framesRead += completeFrames;
            if (completeFrames < chunkFrames)
                break;
        }

        return totalRead;
    }

    public float[] ReadAllForTests()
    {
        float[] result = new float[checked((int)FrameCount * 2)];
        int read = ReadFrames(result, (int)FrameCount);
        return read == FrameCount ? result : result[..(read * 2)];
    }

    private void DecodeFrames(ReadOnlySpan<byte> bytes, int frames, Span<float> destination)
    {
        int bytesPerSample = _bitsPerSample / 8;
        int sampleIndex = 0;
        for (int frame = 0; frame < frames; frame++)
        {
            int frameStart = frame * _blockAlign;
            if (_channels == 1)
            {
                float sample = DecodeSample(bytes.Slice(frameStart, bytesPerSample));
                destination[sampleIndex++] = sample;
                destination[sampleIndex++] = sample;
            }
            else
            {
                destination[sampleIndex++] = DecodeSample(bytes.Slice(frameStart, bytesPerSample));
                destination[sampleIndex++] = DecodeSample(bytes.Slice(frameStart + bytesPerSample, bytesPerSample));
            }
        }
    }

    private float DecodeSample(ReadOnlySpan<byte> sample)
    {
        if (_isFloat)
            return BinaryPrimitives.ReadSingleLittleEndian(sample);
        return _bitsPerSample switch
        {
            16 => BinaryPrimitives.ReadInt16LittleEndian(sample) / 32768f,
            24 => ((sample[0] | (sample[1] << 8) | ((sbyte)sample[2] << 16))) / 8388608f,
            32 => BinaryPrimitives.ReadInt32LittleEndian(sample) / 2147483648f,
            _ => 0,
        };
    }

    private static void ReadExactly(Stream stream, Span<byte> destination)
    {
        int read = 0;
        while (read < destination.Length)
        {
            int n = stream.Read(destination[read..]);
            if (n == 0)
                throw new EndOfStreamException("Unexpected end of WAV file.");
            read += n;
        }
    }

    public void Dispose() => _stream.Dispose();
}

public static class WavRepair
{
    /// <summary>
    /// Finalizes an interrupted recording from its actual file length: drops an incomplete trailing frame,
    /// writes RIFF or RF64 sizes and flushes the file. Returns the number of valid frames.
    /// </summary>
    public static long RepairInPlace(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite | FileShare.Delete);
        if (stream.Length < WavWriter.HeaderSize)
            throw new InvalidDataException("The partial recording is shorter than a WAV header.");

        Span<byte> header = stackalloc byte[WavWriter.HeaderSize];
        ReadExactlyAtStart(stream, header);
        string id = Encoding.ASCII.GetString(header[..4]);
        if (id is not ("RIFF" or "RF64") || Encoding.ASCII.GetString(header[8..12]) != "WAVE")
            throw new InvalidDataException("The partial recording does not have a WAV header.");
        if (Encoding.ASCII.GetString(header[12..16]) != "fmt " || Encoding.ASCII.GetString(header[72..76]) != "data")
            throw new InvalidDataException("The partial recording does not use the application's WAV layout.");

        int channels = BinaryPrimitives.ReadUInt16LittleEndian(header[22..]);
        int sampleRate = (int)BinaryPrimitives.ReadUInt32LittleEndian(header[24..]);
        int bits = BinaryPrimitives.ReadUInt16LittleEndian(header[34..]);
        int bytesPerFrame = channels * (bits / 8);
        if (channels is < 1 or > 2 || bits != 16 || sampleRate < 8_000 || bytesPerFrame <= 0)
            throw new InvalidDataException("The partial recording has an unsupported format.");

        long available = Math.Max(0, stream.Length - WavWriter.DataOffset);
        long dataBytes = available - available % bytesPerFrame;
        if (stream.Length != WavWriter.DataOffset + dataBytes)
            stream.SetLength(WavWriter.DataOffset + dataBytes);

        bool rf64 = id == "RF64" || dataBytes + WavWriter.HeaderSize > uint.MaxValue - 8;
        stream.Seek(0, SeekOrigin.Begin);
        WavWriter.WriteFinalHeader(stream, dataBytes, sampleRate, channels, rf64);
        stream.Flush(flushToDisk: true);
        return dataBytes / bytesPerFrame;
    }

    private static void ReadExactlyAtStart(Stream stream, Span<byte> destination)
    {
        int read = 0;
        while (read < destination.Length)
        {
            int n = stream.Read(destination[read..]);
            if (n == 0)
                throw new EndOfStreamException();
            read += n;
        }
    }
}
