using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using TezaSoe.SystemAudioRecording.Core;

namespace SystemAudioRecorder.App.Services;

public sealed class GitHubUpdateCheckService : IUpdateCheckService, IDisposable
{
    internal static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(10);
    private readonly HttpClient _httpClient;
    private readonly TimeSpan _timeout;

    public GitHubUpdateCheckService(HttpMessageHandler? handler = null, TimeSpan? timeout = null)
    {
        _httpClient = handler is null
            ? new HttpClient()
            : new HttpClient(handler, disposeHandler: false);
        _httpClient.Timeout = Timeout.InfiniteTimeSpan;
        _timeout = timeout ?? DefaultTimeout;
    }

    public async Task<UpdateCheckResult> CheckLatestAsync(CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(_timeout);
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, AppConstants.LatestReleaseApiUrl);
            request.Headers.UserAgent.Add(new ProductInfoHeaderValue("SystemAudioRecorder", AppConstants.Version));
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));
            using HttpResponseMessage response = await _httpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token).ConfigureAwait(false);
            if (response.StatusCode == HttpStatusCode.NotFound)
                return new UpdateCheckResult(UpdateCheckOutcome.NoReleaseYet);
            if (!response.IsSuccessStatusCode)
                return new UpdateCheckResult(UpdateCheckOutcome.Failed);

            string json = await response.Content.ReadAsStringAsync(timeout.Token).ConfigureAwait(false);
            return ParseRelease(json);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException)
        {
            return new UpdateCheckResult(UpdateCheckOutcome.Failed);
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or JsonException or InvalidOperationException)
        {
            return new UpdateCheckResult(UpdateCheckOutcome.Failed);
        }
    }

    internal static UpdateCheckResult ParseRelease(string json)
    {
        try
        {
            using JsonDocument document = JsonDocument.Parse(json);
            if (document.RootElement.ValueKind != JsonValueKind.Object
                || !document.RootElement.TryGetProperty("tag_name", out JsonElement tagElement)
                || tagElement.ValueKind != JsonValueKind.String)
            {
                return new UpdateCheckResult(UpdateCheckOutcome.Failed);
            }

            string? tag = tagElement.GetString()?.Trim();
            if (string.IsNullOrWhiteSpace(tag))
                return new UpdateCheckResult(UpdateCheckOutcome.Failed);
            string normalized = tag.StartsWith('v') || tag.StartsWith('V') ? tag[1..] : tag;
            if (!Version.TryParse(normalized, out Version? latest))
                return new UpdateCheckResult(UpdateCheckOutcome.Failed);
            if (!Version.TryParse(AppConstants.Version, out Version? current))
                return new UpdateCheckResult(UpdateCheckOutcome.Failed);
            return latest > current
                ? new UpdateCheckResult(UpdateCheckOutcome.NewerVersionAvailable, normalized)
                : new UpdateCheckResult(UpdateCheckOutcome.UpToDate);
        }
        catch (JsonException)
        {
            return new UpdateCheckResult(UpdateCheckOutcome.Failed);
        }
    }

    public void Dispose() => _httpClient.Dispose();
}
