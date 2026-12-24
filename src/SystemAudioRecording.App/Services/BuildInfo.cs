using System.Reflection;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;

namespace SystemAudioRecording.App.Services;

public static class BuildInfo
{
    private static readonly Regex CommitHashPattern = new("^[0-9a-f]{7,40}$", RegexOptions.Compiled);

    public static string? Commit => NormalizeCommit(ReadMetadata("Commit"));

    public static string? BuildDate => ReadMetadata("BuildDate");

    public static string? BuildText => FormatBuildText(BuildDate, Commit);

    public static string? NormalizeCommit(string? commit)
    {
        string? trimmed = commit?.Trim();
        if (string.IsNullOrEmpty(trimmed) || !CommitHashPattern.IsMatch(trimmed))
            return null;
        return trimmed;
    }

    public static string FormatBuildText(string? buildDate, string? commit)
    {
        string? validCommit = NormalizeCommit(commit);
        bool hasDate = !string.IsNullOrWhiteSpace(buildDate);
        bool hasCommit = validCommit is not null;
        if (!hasDate && !hasCommit)
            return null;
        if (hasDate && hasCommit)
            return $"Built {buildDate!.Trim()} · commit {validCommit}";
        if (hasDate)
            return $"Built {buildDate!.Trim()}";
        return $"Built commit {validCommit}";
    }

    public static string RuntimeText
    {
        get
        {
            string runtime = RuntimeInformation.FrameworkDescription;
            string avalonia = FormatAssemblyVersion(typeof(Avalonia.Application).Assembly);
            return $"{runtime} · Avalonia {avalonia}";
        }
    }

    private static string FormatAssemblyVersion(Assembly assembly)
    {
        Version? version = assembly.GetName().Version;
        if (version is null)
            return "unknown";
        return version.Revision > 0
            ? $"{version.Major}.{version.Minor}.{version.Build}.{version.Revision}"
            : $"{version.Major}.{version.Minor}.{version.Build}";
    }

    private static string? ReadMetadata(string key)
    {
        foreach (AssemblyMetadataAttribute attribute in typeof(BuildInfo).Assembly.GetCustomAttributes<AssemblyMetadataAttribute>())
        {
            if (attribute.Key == key && !string.IsNullOrWhiteSpace(attribute.Value))
                return attribute.Value.Trim();
        }
        return null;
    }
}
