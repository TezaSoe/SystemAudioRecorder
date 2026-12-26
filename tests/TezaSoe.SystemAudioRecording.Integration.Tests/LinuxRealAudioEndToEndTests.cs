using System.Diagnostics;
using TezaSoe.SystemAudioRecording.Audio.Linux;
using TezaSoe.SystemAudioRecording.Core;
using TezaSoe.SystemAudioRecording.Core.Audio;
using TezaSoe.SystemAudioRecording.Core.Conversion;
using TezaSoe.SystemAudioRecording.Core.Models;
using TezaSoe.SystemAudioRecording.Core.Recording;
using Xunit;

namespace TezaSoe.SystemAudioRecording.Integration.Tests;

/// <summary>
/// End-to-end proof against a real PulseAudio server with null sinks. Requires a running sound server and is
/// skipped unless SAR_REAL_PULSE=1 is set. Tool paths default to pactl/parec/pacat on PATH and can be pointed
/// elsewhere with SAR_PACTL_PATH, SAR_PAREC_PATH and SAR_PACAT_PATH.
/// </summary>
public class LinuxRealAudioEndToEndTests
{
    private const string EnableVariable = "SAR_REAL_PULSE";

    private static bool Enabled => Environment.GetEnvironmentVariable(EnableVariable) == "1";

    private static string PactlPath => ToolPath("SAR_PACTL_PATH", "pactl");
    private static string ParecPath => ToolPath("SAR_PAREC_PATH", "parec");
    private static string PacatPath => ToolPath("SAR_PACAT_PATH", "pacat");

    private static string ToolPath(string variable, string fallback)
    {
        string? value = Environment.GetEnvironmentVariable(variable);
        return string.IsNullOrWhiteSpace(value) ? fallback : value;
    }

    [Fact]
    public async Task RealPulse_WholeSystemCapture_Wav_ContainsBothTones()
    {
        Assert.SkipUnless(Enabled, $"Set {EnableVariable}=1 with a running PulseAudio server and null sinks to run real-audio tests.");
        await using var pulse = new RealPulse();
        using var player440 = new TonePlayer(pulse.Pacat, pulse.SinkA, "sar_e2e_sys_a", 440);
        using var player1000 = new TonePlayer(pulse.Pacat, pulse.SinkA, "sar_e2e_sys_b", 1000);
        await Task.Delay(400);
        (RecordingResult result, float[] samples) = await RecordAsync(pulse, RecordingFormat.Wav, 192, new RecordingSourceRequest(RecordingSourceKind.System));
        double duration = samples.Length / 2.0 / 48_000;
        Assert.InRange(duration, 2.0, 6.5);
        float[] middle = Segment(samples, 1.8, duration - 0.4);
        Assert.InRange(AmplitudeAt(middle, 440), 0.15, 0.55);
        Assert.InRange(AmplitudeAt(middle, 1000), 0.15, 0.55);

        string wav = Assert.Single(result.OutputPaths, p => p.EndsWith(".wav", StringComparison.OrdinalIgnoreCase));
        using var reader = new WavReader(wav);
        Assert.Equal(48_000, reader.SampleRate);
        Assert.Equal(2, reader.Channels);
    }

    [Fact]
    public async Task RealPulse_DefaultSinkSwitch_DuringRecording_FollowsNewSinkWithoutStopping()
    {
        Assert.SkipUnless(Enabled, $"Set {EnableVariable}=1 with a running PulseAudio server and null sinks to run real-audio tests.");
        await using var pulse = new RealPulse();
        using var toneA = new TonePlayer(pulse.Pacat, pulse.SinkA, "sar_e2e_switch_a", 440);
        TonePlayer? toneB = null;
        await Task.Delay(400);

        var backend = new LinuxAudioCaptureBackend(pulse.Pactl, pulse.Parec, pulse.StatePath);
        Assert.True(backend.Availability.IsSupported, backend.Availability.Reason);
        await using var engine = new RecordingEngine(backend, new AudioConversionService());
        var messages = new List<RecordingMessage>();
        engine.Message += message =>
        {
            lock (messages)
                messages.Add(message);
        };

        var clock = Stopwatch.StartNew();
        await engine.StartAsync(RequestFor(pulse.SaveFolder, RecordingFormat.Wav, 192, new RecordingSourceRequest(RecordingSourceKind.System)));
        await Task.Delay(2_200);
        pulse.SetDefaultSink(pulse.SinkB);
        await Task.Delay(100);
        toneB = new TonePlayer(pulse.Pacat, pulse.SinkB, "sar_e2e_switch_b", 1000);
        try
        {
            await Task.Delay(2_200);
        }
        finally
        {
            toneB.Dispose();
        }
        double clockSeconds = clock.Elapsed.TotalSeconds;
        RecordingResult result = await engine.StopAsync();

        Assert.True(result.Succeeded, result.Message);
        string output = Assert.Single(result.OutputPaths);
        float[] samples = ReadDecoded(output);
        double duration = samples.Length / 2.0 / 48_000;
        Assert.InRange(duration, clockSeconds - 0.3, clockSeconds + 0.3);

        float[] before = Segment(samples, 1.6, 2.1);
        Assert.InRange(AmplitudeAt(before, 440), 0.15, 0.55);
        Assert.True(AmplitudeAt(before, 1000) < 0.03, $"The other sink's 1000 Hz leaked before the switch: {AmplitudeAt(before, 1000):F4}");

        float[] after = Segment(samples, duration - 1.2, duration - 0.4);
        Assert.InRange(AmplitudeAt(after, 1000), 0.15, 0.55);

        lock (messages)
            Assert.DoesNotContain(messages, m => m.Text.Contains("changed or removed", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task RealPulse_WholeSystemCapture_Mp3_ContainsBothTones()
    {
        Assert.SkipUnless(Enabled, $"Set {EnableVariable}=1 with a running PulseAudio server and null sinks to run real-audio tests.");
        await using var pulse = new RealPulse();
        using var player440 = new TonePlayer(pulse.Pacat, pulse.SinkA, "sar_e2e_mp3_a", 440);
        using var player1000 = new TonePlayer(pulse.Pacat, pulse.SinkA, "sar_e2e_mp3_b", 1000);
        await Task.Delay(400);
        (RecordingResult result, float[] samples) = await RecordAsync(pulse, RecordingFormat.Mp3, 192, new RecordingSourceRequest(RecordingSourceKind.System));
        double duration = samples.Length / 2.0 / 48_000;
        Assert.InRange(duration, 2.0, 6.5);
        float[] middle = Segment(samples, 1.8, duration - 0.4);
        Assert.InRange(AmplitudeAt(middle, 440), 0.1, 0.7);
        Assert.InRange(AmplitudeAt(middle, 1000), 0.1, 0.7);

        string mp3 = Assert.Single(result.OutputPaths);
        Assert.EndsWith(".mp3", mp3, StringComparison.OrdinalIgnoreCase);
        Assert.False(File.Exists(Path.ChangeExtension(mp3, ".wav")), "The intermediate WAV should be removed after the MP3 output was verified.");
    }

    [Fact]
    public async Task RealPulse_SingleAppCapture_ContainsOnlyTheTargetApp()
    {
        Assert.SkipUnless(Enabled, $"Set {EnableVariable}=1 with a running PulseAudio server and null sinks to run real-audio tests.");
        await using var pulse = new RealPulse();
        using var appA = new TonePlayer(pulse.Pacat, pulse.SinkA, "sar_e2e_app_a", 440);
        using var appB = new TonePlayer(pulse.Pacat, pulse.SinkB, "sar_e2e_app_b", 1000);
        await Task.Delay(500);
        (RecordingResult result, float[] samples) = await RecordAsync(
            pulse, RecordingFormat.Wav, 192,
            new RecordingSourceRequest(RecordingSourceKind.Application, ApplicationId: "pulse:sar_e2e_app_a", ApplicationName: "sar_e2e_app_a"));
        double duration = samples.Length / 2.0 / 48_000;
        Assert.InRange(duration, 2.0, 6.5);
        float[] middle = Segment(samples, 1.8, duration - 0.4);
        Assert.InRange(AmplitudeAt(middle, 440), 0.15, 0.55);
        Assert.True(AmplitudeAt(middle, 1000) < 0.03, $"Other app's 1000 Hz leaked into single-app capture: {AmplitudeAt(middle, 1000):F4}");
        Assert.True(Rms(middle) > 0.05, "Single-app capture was silent.");

        string parecLog = pulse.ReadParecLog();
        Assert.Contains("--monitor-stream=", parecLog);
        Assert.DoesNotContain("load-module", pulse.ReadPactlLog());
    }

    [Fact]
    public async Task RealPulse_SingleAppCapture_SilenceWhileStopped_NewStreamIncluded_EndsWhenAppExits()
    {
        Assert.SkipUnless(Enabled, $"Set {EnableVariable}=1 with a running PulseAudio server and null sinks to run real-audio tests.");
        await using var pulse = new RealPulse();
        var appA1 = new TonePlayer(pulse.Pacat, pulse.SinkA, "sar_e2e_app_a", 440);
        var appA2 = new TonePlayer(pulse.Pacat, pulse.SinkB, "sar_e2e_app_a", 1000, paused: true);
        var appB = new TonePlayer(pulse.Pacat, pulse.SinkB, "sar_e2e_app_b", 300);
        var backend = new LinuxAudioCaptureBackend(pulse.Pactl, pulse.Parec, pulse.StatePath);
        Assert.True(backend.Availability.IsSupported, backend.Availability.Reason);
        var engine = new RecordingEngine(backend, new AudioConversionService());
        var completed = new TaskCompletionSource<RecordingResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        engine.Completed += result => completed.TrySetResult(result);
        try
        {
            RecordingRequest request = RequestFor(pulse.SaveFolder, RecordingFormat.Wav, 192,
                new RecordingSourceRequest(RecordingSourceKind.Application, ApplicationId: "pulse:sar_e2e_app_a", ApplicationName: "sar_e2e_app_a"));
            await engine.StartAsync(request);
            appA1.EnsureStarted();
            await Task.Delay(100);

            // 0.0-2.5 s: app A plays 440 Hz (app B plays 300 Hz on the other sink, must never appear).
            await Task.Delay(2_500);

            // 2.5-4.0 s: app A stops playing while its process stays alive -> silence, recording continues.
            appA1.Paused = true;
            await Task.Delay(1_500);

            // 4.0-6.0 s: app A resumes 440 Hz and opens a second stream with 1000 Hz.
            appA1.Paused = false;
            appA2.Paused = false;
            await Task.Delay(2_000);

            // 6.0 s: app A exits (its streams close and its processes end) -> the recording ends by itself.
            appA1.Dispose();
            appA2.Dispose();
            appB.Paused = true;

            RecordingResult result = await completed.Task.WaitAsync(TimeSpan.FromSeconds(16));
            Assert.True(result.Succeeded, result.Message);
            Assert.Contains("exited", result.Message, StringComparison.OrdinalIgnoreCase);
            string wav = Assert.Single(result.OutputPaths, p => p.EndsWith(".wav", StringComparison.OrdinalIgnoreCase));
            float[] samples = ReadAll(wav);
            double duration = samples.Length / 2.0 / 48_000;
            Assert.InRange(duration, 5.0, 11.0);

            // Classify 0.1 s windows so the check does not depend on how long parec took to attach.
            int windows = (int)(duration / 0.1);
            var phases = new List<char>(windows);
            for (int w = 0; w < windows; w++)
            {
                float[] window = Segment(samples, w * 0.1, (w + 1) * 0.1);
                double rms = Rms(window);
                double a440 = AmplitudeAt(window, 440);
                double a1000 = AmplitudeAt(window, 1000);
                double a300 = AmplitudeAt(window, 300);
                Assert.True(a300 < 0.03, $"Other app's 300 Hz leaked at {w * 0.1:F1}s: {a300:F4}");
                bool only440 = rms > 0.03 && a440 > 0.1 && a1000 < 0.03;
                bool both = rms > 0.05 && a440 > 0.1 && a1000 > 0.1;
                bool silent = rms < 0.005;
                phases.Add(only440 ? 'A' : both ? 'B' : silent ? '.' : '?');
            }

            string pattern = new(phases.ToArray());
            int firstA = pattern.IndexOf('A');
            int lastA = pattern.LastIndexOf('A');
            int firstB = pattern.IndexOf('B');
            Assert.True(firstA >= 0, $"No 440 Hz-only segment found. Pattern: {pattern}");
            Assert.True(firstB > lastA, $"No both-streams segment after the 440 Hz-only segment. Pattern: {pattern}");
            Assert.True(phases.Count(c => c == 'A') >= 5, $"Expected at least 0.5 s of 440 Hz-only audio. Pattern: {pattern}");
            Assert.True(phases.Count(c => c == 'B') >= 5, $"Expected at least 0.5 s with both streams. Pattern: {pattern}");

            // Between the last 440-only window and the first both-streams window there is the pause: silence only.
            var gap = phases.GetRange(lastA + 1, firstB - lastA - 1);
            Assert.True(gap.Count(c => c == '.') >= 7, $"Expected at least 0.7 s of silence while the app was paused. Pattern: {pattern}");
            Assert.DoesNotContain('A', gap);
            Assert.DoesNotContain('B', gap);

            // The recording ends only after the app exits: the tail after the last tone is silence for the exit grace.
            int lastB = pattern.LastIndexOf('B');
            int trailingSilence = phases.Skip(lastB + 1).Count(c => c == '.');
            Assert.True(trailingSilence >= 8, $"Expected silence until the app exit grace ends. Pattern: {pattern}");
        }
        finally
        {
            appA1.Dispose();
            appA2.Dispose();
            appB.Dispose();
            await engine.DisposeAsync();
        }
    }

    private static RecordingRequest RequestFor(string folder, RecordingFormat format, int bitrate, params RecordingSourceRequest[] sources) =>
        new(folder, OutputMode.Mixed, format, bitrate, AppConstants.DefaultOpusBitrateKbps, sources);

    private static async Task<(RecordingResult Result, float[] Samples)> RecordAsync(
        RealPulse pulse, RecordingFormat format, int bitrate, params RecordingSourceRequest[] sources)
    {
        var backend = new LinuxAudioCaptureBackend(pulse.Pactl, pulse.Parec, pulse.StatePath);
        Assert.True(backend.Availability.IsSupported, backend.Availability.Reason);
        var engine = new RecordingEngine(backend, new AudioConversionService());
        try
        {
            await engine.StartAsync(RequestFor(pulse.SaveFolder, format, bitrate, sources));
            await Task.Delay(5_000);
            RecordingResult result = await engine.StopAsync();
            Assert.True(result.Succeeded, result.Message);
            string output = Assert.Single(result.OutputPaths);
            return (result, ReadDecoded(output));
        }
        finally
        {
            await engine.DisposeAsync();
        }
    }

    private static float[] ReadAll(string wav)
    {
        using var reader = new WavReader(wav);
        var samples = new float[reader.FrameCount * 2];
        int read = reader.ReadFrames(samples, (int)reader.FrameCount);
        Assert.Equal(reader.FrameCount, read);
        return samples;
    }

    private static float[] ReadDecoded(string path)
    {
        using IAudioDecoder decoder = AudioCodecFactory.OpenDecoder(path);
        var all = new List<float>();
        var buffer = new float[48_000 * 2];
        while (true)
        {
            int frames = decoder.Read(buffer, buffer.Length / 2);
            if (frames <= 0)
                break;
            all.AddRange(buffer.AsSpan(0, frames * 2).ToArray());
        }

        return [.. all];
    }

    private static double AmplitudeAt(float[] stereo, double frequency)
    {
        int frames = stereo.Length / 2;
        double real = 0, imaginary = 0, weightSum = 0;
        for (int i = 0; i < frames; i++)
        {
            double window = 0.5 - 0.5 * Math.Cos(2 * Math.PI * i / (frames - 1));
            double sample = stereo[i * 2] * window;
            double angle = 2 * Math.PI * frequency * i / 48_000;
            real += sample * Math.Cos(angle);
            imaginary -= sample * Math.Sin(angle);
            weightSum += window;
        }

        return 2 * Math.Sqrt(real * real + imaginary * imaginary) / weightSum;
    }

    private static float[] Segment(float[] stereo, double startSeconds, double endSeconds)
    {
        int totalFrames = stereo.Length / 2;
        int start = Math.Clamp((int)(startSeconds * 48_000), 0, totalFrames);
        int end = Math.Clamp((int)(endSeconds * 48_000), start, totalFrames);
        var segment = new float[(end - start) * 2];
        Array.Copy(stereo, start * 2, segment, 0, segment.Length);
        return segment;
    }

    private static double Rms(float[] stereo)
    {
        double sum = 0;
        foreach (float sample in stereo)
            sum += sample * sample;
        return stereo.Length == 0 ? 0 : Math.Sqrt(sum / stereo.Length);
    }

    /// <summary>Two private null sinks on the real sound server; the first becomes the default sink. Cleaned up on dispose.</summary>
    private sealed class RealPulse : IAsyncDisposable
    {
        private readonly List<int> _modules = [];
        private readonly List<TonePlayer> _priming = [];
        private string? _originalDefaultSink;

        public RealPulse()
        {
            string token = Guid.NewGuid().ToString("N")[..8];
            SinkA = "sar_e2e_" + token + "_a";
            SinkB = "sar_e2e_" + token + "_b";
            Root = Path.Combine(Path.GetTempPath(), "sar-real-e2e", token);
            Directory.CreateDirectory(Root);
            SaveFolder = Path.Combine(Root, "recordings");
            Directory.CreateDirectory(SaveFolder);
            StatePath = Path.Combine(Root, "capture-modules.txt");
            LogPath = Path.Combine(Root, "pactl.log");
            ParecLogPath = Path.Combine(Root, "parec.log");
            Pactl = WriteWrapper("pactl-wrapper", PactlPath, LogPath);
            Parec = WriteWrapper("parec-wrapper", ParecPath, ParecLogPath);
            _originalDefaultSink = RunPactl("get-default-sink").StdOut.Trim();
            _modules.Add(LoadNullSink(SinkA));
            _modules.Add(LoadNullSink(SinkB));
            RunPactl("set-default-sink", SinkA);
            // An idle null sink keeps its default high latency, and the first monitor data can be
            // delayed by 1-2 s. Keep both sinks running at low latency before each test.
            _priming.Add(new TonePlayer(PacatPath, SinkA, "sar_e2e_prime_" + token + "_a", 440, amplitude: 0));
            _priming.Add(new TonePlayer(PacatPath, SinkB, "sar_e2e_prime_" + token + "_b", 440, amplitude: 0));
            // A fresh null sink serves its first monitor chunk after ~1.5 s; once one monitor stream
            // has connected, the sink runs at low latency and later probes return data immediately.
            WarmMonitor(SinkA).GetAwaiter().GetResult();
            WarmMonitor(SinkB).GetAwaiter().GetResult();
        }

        private static async Task WarmMonitor(string sink)
        {
            var startInfo = new ProcessStartInfo
            {
                FileName = ParecPath,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
            };
            foreach (string argument in new[]
                     {
                         $"--device={sink}.monitor", "--format=s16le", "--rate=48000", "--channels=2", "--raw",
                         "--latency-msec=20", "--client-name=sar_e2e_warmup",
                     })
                startInfo.ArgumentList.Add(argument);
            using var process = new Process { StartInfo = startInfo };
            if (!process.Start())
                return;
            _ = process.StandardError.ReadToEndAsync(CancellationToken.None);
            var buffer = new byte[960 * 2 * 2];
            int total = 0;
            using var timeout = new CancellationTokenSource(2_500);
            try
            {
                while (total < buffer.Length)
                {
                    int read = await process.StandardOutput.BaseStream
                        .ReadAsync(buffer.AsMemory(total, buffer.Length - total), timeout.Token).ConfigureAwait(false);
                    if (read <= 0)
                        break;
                    total += read;
                }
            }
            catch (Exception ex) when (ex is OperationCanceledException or IOException)
            {
            }
            finally
            {
                try { if (!process.HasExited) process.Kill(entireProcessTree: true); }
                catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception) { }
            }
        }

        public string SinkA { get; }
        public string SinkB { get; }
        public string Root { get; }
        public string SaveFolder { get; }
        public string StatePath { get; }
        public string LogPath { get; }
        public string ParecLogPath { get; }
        public string Pactl { get; }
        public string Parec { get; }
        public string Pacat => PacatPath;

        private string WriteWrapper(string name, string realTool, string logPath)
        {
            string path = Path.Combine(Root, name);
            File.WriteAllText(path, "#!/bin/sh\necho \"$@\" >> '" + logPath + "'\nexec '" + realTool + "' \"$@\"\n");
            File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            return path;
        }

        public void SetDefaultSink(string sink)
        {
            var result = RunPactl("set-default-sink", sink);
            Assert.True(result.ExitCode == 0, "pactl set-default-sink failed: " + result.StdErr);
        }

        public string ReadPactlLog() => File.Exists(LogPath) ? File.ReadAllText(LogPath) : "";
        public string ReadParecLog() => File.Exists(ParecLogPath) ? File.ReadAllText(ParecLogPath) : "";

        private int LoadNullSink(string name)
        {
            var result = RunPactl("load-module", "module-null-sink", $"sink_name={name} rate=48000 channels=2 sink_properties=device.description={name}");
            Assert.True(result.ExitCode == 0, "pactl load-module module-null-sink failed: " + result.StdErr);
            return int.Parse(result.StdOut.Trim());
        }

        private ProcessResult RunPactl(params string[] arguments)
        {
            var startInfo = new ProcessStartInfo
            {
                FileName = PactlPath,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
            };
            foreach (string argument in arguments)
                startInfo.ArgumentList.Add(argument);
            using var process = Process.Start(startInfo)!;
            string stdout = process.StandardOutput.ReadToEnd();
            string stderr = process.StandardError.ReadToEnd();
            process.WaitForExit();
            return new ProcessResult(process.ExitCode, stdout, stderr);
        }

        private sealed record ProcessResult(int ExitCode, string StdOut, string StdErr);

        public ValueTask DisposeAsync()
        {
            foreach (TonePlayer player in _priming)
            {
                try { player.Dispose(); }
                catch (Exception ex) when (ex is InvalidOperationException or IOException) { }
            }
            try
            {
                foreach (int module in _modules)
                    RunPactl("unload-module", module.ToString());
                if (!string.IsNullOrWhiteSpace(_originalDefaultSink))
                    RunPactl("set-default-sink", _originalDefaultSink);
            }
            catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
            {
            }

            try
            {
                if (Directory.Exists(Root))
                    Directory.Delete(Root, recursive: true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
            }

            return ValueTask.CompletedTask;
        }
    }

    /// <summary>Plays a steady sine into a real sink through pacat so it appears as a normal PulseAudio client.</summary>
    private sealed class TonePlayer : IDisposable
    {
        private const int SampleRate = 48_000;
        private const int ChunkFrames = 960;

        private readonly double _frequency;
        private readonly Process _pacat;
        private readonly CancellationTokenSource _cancellation = new();
        private readonly Task _writer;
        private int _disposed;
        private long _frame;

        public TonePlayer(string pacat, string sink, string clientName, double frequency, double amplitude = 0.3, bool paused = false)
        {
            _frequency = frequency;
            _amplitude = amplitude;
            Paused = paused;
            var startInfo = new ProcessStartInfo
            {
                FileName = pacat,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
            };
            foreach (string argument in new[]
                     {
                         "--playback", $"--device={sink}", "--format=s16le", $"--rate={SampleRate}", "--channels=2", "--raw",
                         "--latency-msec=20", $"--client-name={clientName}",
                     })
                startInfo.ArgumentList.Add(argument);
            _pacat = new Process { StartInfo = startInfo };
            _pacat.Start();
            _writer = Task.Run(WriteLoop);
        }

        private readonly double _amplitude;

        public volatile bool Paused;

        public bool EnsureStarted() => !_pacat.HasExited;

        private async Task WriteLoop()
        {
            var bytes = new byte[ChunkFrames * 4];
            var watch = Stopwatch.StartNew();
            long producedFrames = 0;
            try
            {
                Stream input = _pacat.StandardInput.BaseStream;
                while (!_cancellation.IsCancellationRequested)
                {
                    if (Paused)
                    {
                        await Task.Delay(10, _cancellation.Token).ConfigureAwait(false);
                        continue;
                    }

                    for (int i = 0; i < ChunkFrames; i++)
                    {
                        double phase = ((_frame + i) % SampleRate) * (_frequency / SampleRate);
                        double value = Math.Sin(2 * Math.PI * phase) * _amplitude;
                        short sample = (short)Math.Clamp((int)Math.Round(value * 32767), short.MinValue, short.MaxValue);
                        bytes[i * 4] = (byte)(sample & 0xFF);
                        bytes[i * 4 + 1] = (byte)((sample >> 8) & 0xFF);
                        bytes[i * 4 + 2] = bytes[i * 4];
                        bytes[i * 4 + 3] = bytes[i * 4 + 1];
                    }

                    _frame += ChunkFrames;
                    producedFrames += ChunkFrames;
                    await input.WriteAsync(bytes, _cancellation.Token).ConfigureAwait(false);
                    await input.FlushAsync(_cancellation.Token).ConfigureAwait(false);
                    long dueMs = producedFrames * 1000 / SampleRate;
                    long waitMs = dueMs - watch.ElapsedMilliseconds;
                    if (waitMs > 0)
                        await Task.Delay((int)waitMs, _cancellation.Token).ConfigureAwait(false);
                }
            }
            catch (Exception ex) when (ex is OperationCanceledException or IOException or ObjectDisposedException)
            {
            }
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
                return;
            _cancellation.Cancel();
            try
            {
                _pacat.StandardInput.Close();
            }
            catch (Exception ex) when (ex is IOException or ObjectDisposedException or InvalidOperationException)
            {
            }

            try
            {
                if (!_pacat.WaitForExit(1_500))
                    _pacat.Kill(entireProcessTree: true);
            }
            catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception)
            {
            }

            try { _writer.Wait(TimeSpan.FromSeconds(1)); } catch (AggregateException) { }
            _pacat.Dispose();
            _cancellation.Dispose();
        }
    }
}
