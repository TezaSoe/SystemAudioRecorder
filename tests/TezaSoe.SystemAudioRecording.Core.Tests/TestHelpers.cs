using TezaSoe.SystemAudioRecording.Core.Audio;
using TezaSoe.SystemAudioRecording.Core.Conversion;
using TezaSoe.SystemAudioRecording.Core.Models;

namespace TezaSoe.SystemAudioRecording.Core.Tests;

internal sealed class TempFolder : IDisposable
{
    public TempFolder(string prefix = "sar-test")
    {
        Path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "sar-tests", prefix + "-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path);
    }

    public string Path { get; }

    public string File(string name) => System.IO.Path.Combine(Path, name);

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(Path))
                Directory.Delete(Path, recursive: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }
}

internal static class TestAudio
{
    public static float[] Tone(double frequency, double seconds, double amplitude = 0.4, int sampleRate = 48_000, int channels = 2)
    {
        int frames = (int)Math.Round(seconds * sampleRate);
        var samples = new float[frames * channels];
        for (int i = 0; i < frames; i++)
        {
            float value = (float)(Math.Sin(2 * Math.PI * frequency * i / sampleRate) * amplitude);
            for (int c = 0; c < channels; c++)
                samples[i * channels + c] = value;
        }

        return samples;
    }

    /// <summary>Windowed single-frequency DFT amplitude of the left channel (tones are identical on both sides in tests).</summary>
    public static double AmplitudeAt(ReadOnlySpan<float> stereoInterleaved, double frequency, int sampleRate = 48_000)
    {
        int frames = stereoInterleaved.Length / 2;
        if (frames < 16)
            return 0;
        double real = 0, imaginary = 0, weightSum = 0;
        for (int i = 0; i < frames; i++)
        {
            double window = 0.5 - 0.5 * Math.Cos(2 * Math.PI * i / (frames - 1));
            double sample = stereoInterleaved[i * 2] * window;
            double angle = 2 * Math.PI * frequency * i / sampleRate;
            real += sample * Math.Cos(angle);
            imaginary -= sample * Math.Sin(angle);
            weightSum += window;
        }

        return 2 * Math.Sqrt(real * real + imaginary * imaginary) / weightSum;
    }

    public static double MaxAbs(ReadOnlySpan<float> stereoInterleaved)
    {
        double max = 0;
        for (int i = 0; i < stereoInterleaved.Length; i++)
        {
            double value = Math.Abs(stereoInterleaved[i]);
            if (value > max)
                max = value;
        }
        return max;
    }

    public static float[] ReadAll(string path)
    {
        using IAudioDecoder decoder = AudioCodecFactory.OpenDecoder(path);
        var chunks = new List<float[]>();
        var buffer = new float[4096 * 2];
        int total = 0;
        while (true)
        {
            int frames = decoder.Read(buffer, 4096);
            if (frames <= 0)
                break;
            chunks.Add(buffer.AsSpan(0, frames * 2).ToArray());
            total += frames;
        }

        var result = new float[total * 2];
        int offset = 0;
        foreach (float[] chunk in chunks)
        {
            chunk.CopyTo(result, offset);
            offset += chunk.Length;
        }

        return result;
    }

    public static double DurationSeconds(string path)
    {
        using IAudioDecoder decoder = AudioCodecFactory.OpenDecoder(path);
        return decoder.Duration.TotalSeconds;
    }

    public static string WriteWav(string path, double frequency, double seconds, double amplitude = 0.4)
    {
        float[] samples = Tone(frequency, seconds, amplitude);
        var writer = new WavWriter(path);
        writer.WriteFrames(samples, (int)Math.Round(seconds * 48_000));
        writer.FinishAsync().GetAwaiter().GetResult();
        writer.DisposeAsync().AsTask().GetAwaiter().GetResult();
        return path;
    }
}

internal sealed class SynchronousProgress<T> : IProgress<T>
{
    private readonly Action<T> _handler;
    public SynchronousProgress(Action<T> handler) => _handler = handler;
    public void Report(T value) => _handler(value);
}
