namespace SystemAudioRecording.App.Services;

public enum UpdateCheckOutcome
{
    NewerVersionAvailable,
    UpToDate,
    NoReleaseYet,
    Failed,
}

public sealed record UpdateCheckResult(UpdateCheckOutcome Outcome, string? LatestVersion = null);

public interface IUpdateCheckService
{
    Task<UpdateCheckResult> CheckLatestAsync(CancellationToken cancellationToken);
}
