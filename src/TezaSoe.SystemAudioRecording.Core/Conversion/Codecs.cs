using Concentus;
using Concentus.Enums;
using Concentus.Oggfile;
using NLayer;
using TezaSoe.SystemAudioRecording.Core.Audio;
using TezaSoe.SystemAudioRecording.Core.Models;

namespace TezaSoe.SystemAudioRecording.Core.Conversion;

public interface IAudioDecoder : IDisposable
{
    int SourceSampleRate { get; }
    int SourceChannels { get; }
    TimeSpan Duration { get; }

    /// <summary>Reads up to maxFrames of 48 kHz stereo float frames.</summary>
    int Read(Span<float> stereoDestination, int maxFrames);
}

public interface IAudioEncoder : IAsyncDisposable
{
    string TempPath { get; }
    void WriteFrames(ReadOnlySpan<float> interleavedStereo, int frameCount);
    Task FinishAsync(CancellationToken cancellationToken = default);
}

public static class AudioCodecFactory
{
    public static IAudioDecoder OpenDecoder(string path)
    {
        string extension = Path.GetExtension(path).ToLowerInvariant();
        return extension switch
        {
            ".wav" or ".rf64" => new WavAudioDecoder(path),
            ".mp3" => new Mp3AudioDecoder(path),
            ".opus" or ".ogg" => new OpusAudioDecoder(path),
            _ => throw new NotSupportedException($"Unsupported audio file type: {extension}."),
        };
    }

    public static IAudioEncoder CreateEncoder(string tempPath, RecordingFormat format, int bitrateKbps)
    {
        return format switch
        {
            RecordingFormat.Wav => new WavAudioEncoder(tempPath),
            RecordingFormat.Mp3 => new LameMp3Encoder(tempPath, Math.Clamp(bitrateKbps, 64, 320)),
            RecordingFormat.Opus => new OpusAudioEncoder(tempPath, Math.Clamp(bitrateKbps, 24, 256)),
            _ => throw new ArgumentOutOfRangeException(nameof(format)),
        };
    }

    public static RecordingFormat DetectFormat(string path)
    {
        return Path.GetExtension(path).ToLowerInvariant() switch
        {
            ".wav" or ".rf64" => RecordingFormat.Wav,
            ".mp3" => RecordingFormat.Mp3,
            ".opus" or ".ogg" => RecordingFormat.Opus,
            _ => throw new NotSupportedException($"Unsupported audio file type: {Path.GetExtension(path)}."),
        };
    }
}

/// <summary>Reads stereo-native frames from a decoder and resamples them to the 48 kHz project clock.</summary>
internal sealed class ResampledReader
{
    private readonly Func<Span<float>, int> _readNative;
    private readonly int _sourceSampleRate;
    private readonly StreamingResampler _resampler = new();
    private readonly float[] _native = new float[4096 * 2];
    private readonly float[] _output;
    private int _outputPosition;
    private int _outputCount;
    private bool _sourceEnded;

    public ResampledReader(Func<Span<float>, int> readNative, int sourceSampleRate)
    {
        _readNative = readNative;
        _sourceSampleRate = sourceSampleRate;
        double ratio = AppConstants.SampleRate / (double)sourceSampleRate;
        int capacity = (int)Math.Ceiling(4096 * Math.Max(1.0, ratio)) + 64;
        _output = new float[capacity * 2];
    }

    public int Read(Span<float> destination, int maxFrames)
    {
        int produced = 0;
        int capacityFrames = destination.Length / 2;
        int wanted = Math.Min(maxFrames, capacityFrames);
        while (produced < wanted)
        {
            if (_outputPosition < _outputCount)
            {
                int available = _outputCount - _outputPosition;
                int copy = Math.Min(available, wanted - produced);
                _output.AsSpan(_outputPosition * 2, copy * 2).CopyTo(destination[(produced * 2)..]);
                _outputPosition += copy;
                produced += copy;
                continue;
            }

            if (_sourceEnded)
                break;

            int nativeFrames = _readNative(_native);
            if (nativeFrames <= 0)
            {
                _sourceEnded = true;
                break;
            }

            int generated = _resampler.Process(_native, nativeFrames, AppConstants.SampleRate / (double)_sourceSampleRate, _output);
            _outputPosition = 0;
            _outputCount = generated;
        }

        return produced;
    }
}

public sealed class WavAudioDecoder : IAudioDecoder
{
    private readonly WavReader _reader;
    private readonly ResampledReader _resampled;

    public WavAudioDecoder(string path)
    {
        _reader = new WavReader(path);
        SourceSampleRate = _reader.SampleRate;
        SourceChannels = _reader.Channels;
        Duration = _reader.Duration;
        _resampled = new ResampledReader(ReadNative, SourceSampleRate);
    }

    public int SourceSampleRate { get; }
    public int SourceChannels { get; }
    public TimeSpan Duration { get; }

    private int ReadNative(Span<float> stereo)
    {
        int maxFrames = Math.Min(stereo.Length / 2, 4096);
        return _reader.ReadFrames(stereo, maxFrames);
    }

    public int Read(Span<float> stereoDestination, int maxFrames) => _resampled.Read(stereoDestination, maxFrames);

    public void Dispose() => _reader.Dispose();
}

public sealed class Mp3AudioDecoder : IAudioDecoder
{
    private readonly MpegFile _mpeg;
    private readonly ResampledReader _resampled;
    private readonly float[] _raw = new float[4096 * 2];
    private readonly bool _isMono;

    public Mp3AudioDecoder(string path)
    {
        _mpeg = new MpegFile(path);
        SourceSampleRate = _mpeg.SampleRate;
        SourceChannels = _mpeg.Channels;
        _isMono = SourceChannels == 1;
        Duration = _mpeg.Duration;
        if (SourceSampleRate <= 0 || SourceChannels is < 1 or > 2)
        {
            _mpeg.Dispose();
            throw new InvalidDataException("The MP3 file has an unsupported stream format.");
        }

        _resampled = new ResampledReader(ReadNative, SourceSampleRate);
    }

    public int SourceSampleRate { get; }
    public int SourceChannels { get; }
    public TimeSpan Duration { get; }

    private int ReadNative(Span<float> stereo)
    {
        // NLayer returns the number of interleaved float samples written.
        int samplesRead = _mpeg.ReadSamples(_raw.AsSpan());
        if (samplesRead <= 0)
            return 0;
        int frames = samplesRead / SourceChannels;
        if (frames == 0)
            return 0;
        if (_isMono)
            return ChannelConverter.ToStereo(_raw, 1, frames, stereo);
        _raw.AsSpan(0, frames * 2).CopyTo(stereo);
        return frames;
    }

    public int Read(Span<float> stereoDestination, int maxFrames) => _resampled.Read(stereoDestination, maxFrames);

    public void Dispose() => _mpeg.Dispose();
}

public sealed class OpusAudioDecoder : IAudioDecoder
{
    private readonly FileStream _stream;
    private readonly OpusOggReadStream _ogg;
    private readonly ResampledReader _resampled;
    private readonly float[] _packetFloats = new float[5760 * 2];

    public OpusAudioDecoder(string path)
    {
        _stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 64 * 1024, FileOptions.SequentialScan);
        IOpusDecoder decoder = OpusCodecFactory.CreateDecoder(AppConstants.SampleRate, AppConstants.Channels);
        _ogg = new OpusOggReadStream(decoder, _stream);
        SourceSampleRate = AppConstants.SampleRate;
        SourceChannels = AppConstants.Channels;
        Duration = _ogg.TotalTime;
        _resampled = new ResampledReader(ReadNative, SourceSampleRate);
    }

    public int SourceSampleRate { get; }
    public int SourceChannels { get; }
    public TimeSpan Duration { get; }

    private int ReadNative(Span<float> stereo)
    {
        short[]? packet = _ogg.DecodeNextPacket();
        if (packet is null || packet.Length == 0)
            return 0;
        int frames = packet.Length / 2;
        int count = Math.Min(packet.Length, _packetFloats.Length);
        for (int i = 0; i < count; i++)
            _packetFloats[i] = packet[i] / 32768f;
        _packetFloats.AsSpan(0, frames * 2).CopyTo(stereo);
        return frames;
    }

    public int Read(Span<float> stereoDestination, int maxFrames) => _resampled.Read(stereoDestination, maxFrames);

    public void Dispose()
    {
        _ogg.Close();
        _stream.Dispose();
    }
}

public sealed class WavAudioEncoder : IAudioEncoder
{
    private readonly WavWriter _writer;

    public WavAudioEncoder(string tempPath)
    {
        _writer = new WavWriter(tempPath);
        TempPath = _writer.TempPath;
    }

    public string TempPath { get; }

    public void WriteFrames(ReadOnlySpan<float> interleavedStereo, int frameCount) => _writer.WriteFrames(interleavedStereo, frameCount);

    public async Task FinishAsync(CancellationToken cancellationToken = default)
    {
        await _writer.FinishAsync(cancellationToken).ConfigureAwait(false);
        await _writer.DisposeAsync().ConfigureAwait(false);
    }

    public ValueTask DisposeAsync() => _writer.DisposeAsync();
}

public sealed class OpusAudioEncoder : IAudioEncoder
{
    private readonly FileStream _stream;
    private readonly OpusOggWriteStream _ogg;
    private readonly IOpusEncoder _encoder;
    private float[] _frameBuffer = new float[4096 * 2];
    private bool _finished;

    public OpusAudioEncoder(string tempPath, int bitrateKbps)
    {
        TempPath = Path.GetFullPath(tempPath);
        Directory.CreateDirectory(Path.GetDirectoryName(TempPath)!);
        _stream = new FileStream(TempPath, FileMode.CreateNew, FileAccess.Write, FileShare.Read, 64 * 1024, FileOptions.SequentialScan);
        _encoder = OpusCodecFactory.CreateEncoder(AppConstants.SampleRate, AppConstants.Channels, OpusApplication.OPUS_APPLICATION_AUDIO);
        _encoder.Bitrate = bitrateKbps * 1000;
        _encoder.UseVBR = true;
        _encoder.Complexity = 5;
        var tags = new OpusTags { Comment = $"{AppConstants.Name} {AppConstants.Version}" };
        _ogg = new OpusOggWriteStream(_encoder, _stream, tags, AppConstants.SampleRate, 10, leaveOpen: true);
    }

    public string TempPath { get; }

    public void WriteFrames(ReadOnlySpan<float> interleavedStereo, int frameCount)
    {
        if (_finished)
            throw new InvalidOperationException("The Opus encoder has already been finalized.");
        if (frameCount <= 0)
            return;
        int samples = frameCount * 2;
        if (interleavedStereo.Length < samples)
            throw new ArgumentException("Not enough stereo samples.", nameof(interleavedStereo));
        if (_frameBuffer.Length < samples)
            _frameBuffer = new float[samples];
        interleavedStereo[..samples].CopyTo(_frameBuffer);
        _ogg.WriteSamples(_frameBuffer, 0, samples);
    }

    public Task FinishAsync(CancellationToken cancellationToken = default)
    {
        if (_finished)
            return Task.CompletedTask;
        _ogg.Finish();
        _stream.Flush(flushToDisk: true);
        _finished = true;
        return Task.CompletedTask;
    }

    public ValueTask DisposeAsync()
    {
        _stream.Dispose();
        return ValueTask.CompletedTask;
    }
}
