using System.Security;
using System.Threading.Channels;
using TezaSoe.SystemAudioRecording.Core.Audio;
using TezaSoe.SystemAudioRecording.Core.Models;
using TezaSoe.SystemAudioRecording.Core.Utilities;

namespace TezaSoe.SystemAudioRecording.Core.Conversion;

public sealed record ConversionRequest(
    string SourcePath,
    string OutputDirectory,
    RecordingFormat TargetFormat,
    int BitrateKbps,
    bool DeleteOriginalAfterSuccess = false,
    string? OutputBaseName = null);

public sealed record ConversionResult(
    string SourcePath,
    string? OutputPath,
    bool Succeeded,
    bool Cancelled,
    string? Error,
    bool OriginalDeleted = false);

public interface IAudioConversionService
{
    Task<ConversionResult> ConvertAsync(ConversionRequest request, IProgress<double>? progress = null, CancellationToken cancellationToken = default);
}

/// <summary>
/// Streaming converter shared by post-recording conversion (R8) and the converter screen (R21).
/// Audio is processed in small blocks; a failed or cancelled file only ever leaves its hidden temporary file behind.
/// </summary>
public sealed class AudioConversionService : IAudioConversionService
{
    private const int BlockFrames = 4096;

    public Task<ConversionResult> ConvertAsync(ConversionRequest request, IProgress<double>? progress = null, CancellationToken cancellationToken = default)
    {
        return Task.Factory.StartNew(
            () => ConvertCore(request, progress, cancellationToken),
            cancellationToken,
            TaskCreationOptions.LongRunning,
            TaskScheduler.Default);
    }

    private static ConversionResult ConvertCore(ConversionRequest request, IProgress<double>? progress, CancellationToken cancellationToken)
    {
        string sourcePath = Path.GetFullPath(request.SourcePath);
        string? tempPath = null;
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!File.Exists(sourcePath))
                return new ConversionResult(request.SourcePath, null, false, false, "The source file no longer exists.");

            string outputDirectory = Path.GetFullPath(request.OutputDirectory);
            if (!Directory.Exists(outputDirectory))
                return new ConversionResult(request.SourcePath, null, false, false, "The output folder does not exist.");

            RecordingFormat inputFormat = AudioCodecFactory.DetectFormat(sourcePath);
            string baseName = string.IsNullOrWhiteSpace(request.OutputBaseName)
                ? Path.GetFileNameWithoutExtension(sourcePath)
                : request.OutputBaseName;
            baseName = SanitizeBaseName(baseName);
            string extension = FormatInfo.Extension(request.TargetFormat);
            tempPath = Path.Combine(outputDirectory, $".{Guid.NewGuid():N}.converting{extension}");

            double expectedSeconds;
            long framesWritten = 0;
            using (IAudioDecoder decoder = AudioCodecFactory.OpenDecoder(sourcePath))
            {
                expectedSeconds = decoder.Duration.TotalSeconds;
                string sourceForEncoder = sourcePath;
                IAudioEncoder encoder = AudioCodecFactory.CreateEncoder(tempPath, request.TargetFormat, request.BitrateKbps);
                try
                {
                    var buffer = new float[BlockFrames * 2];
                    while (true)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        int frames = decoder.Read(buffer, BlockFrames);
                        if (frames <= 0)
                            break;
                        encoder.WriteFrames(buffer, frames);
                        framesWritten += frames;
                        if (expectedSeconds > 0)
                            progress?.Report(Math.Clamp(framesWritten / 48_000d / expectedSeconds, 0, 0.97));
                        else if (framesWritten > 48_000 * 60 * 60)
                            break;
                    }

                    cancellationToken.ThrowIfCancellationRequested();
                    encoder.FinishAsync(cancellationToken).GetAwaiter().GetResult();
                }
                finally
                {
                    encoder.DisposeAsync().AsTask().GetAwaiter().GetResult();
                }

                progress?.Report(1.0);
            }

            if (framesWritten == 0)
                throw new InvalidDataException("The source contains no decodable audio.");

            cancellationToken.ThrowIfCancellationRequested();
            VerifyOutput(tempPath, request.TargetFormat, expectedSeconds, cancellationToken);

            string finalPath = FileNames.GetUniquePath(outputDirectory, baseName, extension);
            for (int attempt = 0; ; attempt++)
            {
                try
                {
                    File.Move(tempPath!, finalPath, overwrite: false);
                    tempPath = null;
                    break;
                }
                catch (IOException) when (File.Exists(finalPath) && attempt < 100)
                {
                    finalPath = FileNames.GetUniquePath(outputDirectory, baseName + "_" + (attempt + 2), extension);
                }
            }

            bool deleted = false;
            if (request.DeleteOriginalAfterSuccess && !string.Equals(sourcePath, Path.GetFullPath(finalPath), StringComparison.OrdinalIgnoreCase))
            {
                try
                {
                    File.Delete(sourcePath);
                    deleted = true;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    // The converted file is valid; report the original as kept rather than losing the result.
                }
            }

            return new ConversionResult(request.SourcePath, finalPath, true, false, null, deleted);
        }
        catch (OperationCanceledException)
        {
            TryDelete(tempPath);
            return new ConversionResult(request.SourcePath, null, false, true, "Conversion cancelled.", false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or NotSupportedException or InvalidOperationException or DllNotFoundException or BadImageFormatException or EndOfStreamException)
        {
            TryDelete(tempPath);
            return new ConversionResult(request.SourcePath, null, false, false, ex.Message, false);
        }
        catch (Exception ex)
        {
            TryDelete(tempPath);
            return new ConversionResult(request.SourcePath, null, false, false, ex.Message, false);
        }
    }

    /// <summary>Opens the converted file and checks it decodes and its duration matches the source.</summary>
    private static void VerifyOutput(string path, RecordingFormat format, double expectedSeconds, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        using IAudioDecoder verification = AudioCodecFactory.OpenDecoder(path);
        var probe = new float[4800 * 2];
        int decoded = verification.Read(probe, 4800);
        if (decoded <= 0)
            throw new InvalidDataException("The converted file could not be decoded.");
        double actualSeconds = verification.Duration.TotalSeconds;
        if (expectedSeconds > 0.05)
        {
            double tolerance = format == RecordingFormat.Wav ? 0.05 : Math.Max(0.35, expectedSeconds * 0.005);
            if (double.IsNaN(actualSeconds) || actualSeconds <= 0 || Math.Abs(actualSeconds - expectedSeconds) > tolerance)
                throw new InvalidDataException($"The converted file's duration ({actualSeconds:0.00}s) does not match the source ({expectedSeconds:0.00}s).");
        }
    }

    private static string SanitizeBaseName(string baseName)
    {
        var invalid = Path.GetInvalidFileNameChars();
        string cleaned = new string(baseName.Select(c => invalid.Contains(c) ? '_' : c).ToArray()).Trim();
        if (cleaned.Length == 0 || cleaned is "." or "..")
            cleaned = "recording";
        return cleaned;
    }

    private static void TryDelete(string? path)
    {
        if (path is null)
            return;
        try
        {
            if (File.Exists(path))
                File.Delete(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }
}

public sealed record BatchConversionOutcome(IReadOnlyList<ConversionResult> Results)
{
    public int Succeeded => Results.Count(r => r.Succeeded);
    public int Failed => Results.Count(r => !r.Succeeded && !r.Cancelled);
    public int Cancelled => Results.Count(r => r.Cancelled);
}

public static class ConversionBatch
{
    /// <summary>Runs files one after another. A corrupt or unsupported file is reported and the batch continues.</summary>
    public static async Task<BatchConversionOutcome> RunAsync(
        IAudioConversionService service,
        IReadOnlyList<ConversionRequest> requests,
        Action<int, ConversionResult>? itemCompleted = null,
        CancellationToken cancellationToken = default)
    {
        var results = new List<ConversionResult>();
        for (int i = 0; i < requests.Count; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            ConversionResult result = await service.ConvertAsync(requests[i], null, cancellationToken).ConfigureAwait(false);
            results.Add(result);
            itemCompleted?.Invoke(i, result);
        }

        return new BatchConversionOutcome(results);
    }
}

/// <summary>Runs conversions on one low-priority background thread so an active recording keeps CPU time.</summary>
public sealed class ConversionQueueService : IAsyncDisposable
{
    private sealed record QueueItem(ConversionRequest Request, IProgress<double>? Progress, CancellationTokenSource Cancellation, TaskCompletionSource<ConversionResult> Completion);
    private readonly Channel<QueueItem> _channel = Channel.CreateUnbounded<QueueItem>(new UnboundedChannelOptions { SingleReader = true, SingleWriter = false });
    private readonly IAudioConversionService _service;
    private readonly Task _worker;

    public ConversionQueueService(IAudioConversionService service)
    {
        _service = service;
        _worker = Task.Factory.StartNew(WorkerLoop, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
    }

    public Task<ConversionResult> EnqueueAsync(ConversionRequest request, IProgress<double>? progress = null, CancellationToken cancellationToken = default)
    {
        var completion = new TaskCompletionSource<ConversionResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var cancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        if (!_channel.Writer.TryWrite(new QueueItem(request, progress, cancellation, completion)))
            throw new ObjectDisposedException(nameof(ConversionQueueService));
        return completion.Task;
    }

    private void WorkerLoop()
    {
        try
        {
            Thread.CurrentThread.Priority = ThreadPriority.BelowNormal;
            Thread.CurrentThread.Name = "SystemAudioRecording converter";
        }
        catch (Exception ex) when (ex is PlatformNotSupportedException or ThreadStateException or SecurityException)
        {
        }

        _ = ProcessLoopAsync();
        // ProcessLoopAsync completes when the channel is closed; keep this thread alive with the continuation.
        while (!_workerFinished.Task.IsCompleted)
            _workerFinished.Task.Wait();
    }

    private readonly TaskCompletionSource _workerFinished = new(TaskCreationOptions.RunContinuationsAsynchronously);

    private async Task ProcessLoopAsync()
    {
        try
        {
            await foreach (QueueItem item in _channel.Reader.ReadAllAsync().ConfigureAwait(false))
            {
                try
                {
                    ConversionResult result = await _service.ConvertAsync(item.Request, item.Progress, item.Cancellation.Token).ConfigureAwait(false);
                    item.Completion.TrySetResult(result);
                }
                catch (OperationCanceledException)
                {
                    item.Completion.TrySetResult(new ConversionResult(item.Request.SourcePath, null, false, true, "Conversion cancelled."));
                }
                catch (Exception ex)
                {
                    item.Completion.TrySetResult(new ConversionResult(item.Request.SourcePath, null, false, false, ex.Message));
                }
                finally
                {
                    item.Cancellation.Dispose();
                }
            }
        }
        finally
        {
            _workerFinished.TrySetResult();
        }
    }

    public async ValueTask DisposeAsync()
    {
        _channel.Writer.TryComplete();
        await _worker.ConfigureAwait(false);
    }
}
