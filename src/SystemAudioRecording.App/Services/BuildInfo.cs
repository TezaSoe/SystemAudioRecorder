using System.Reflection;
using System.Runtime.InteropServices;

namespace SystemAudioRecording.App.Services;

public static class BuildInfo
{
    public static string? Commit => ReadMetadata("Commit");

    public static string? BuildDate => ReadMetadata("BuildDate");

    public static string? BuildText => FormatBuildText(BuildDate, Commit);

    public static string FormatBuildText(string? buildDate, string? commit)
    {
        bool hasDate = !string.IsNullOrWhiteSpace(buildDate);
        bool hasCommit = !string.IsNullOrWhiteSpace(commit);
        if (!hasDate && !hasCommit)
            return null;
        if (hasDate && hasCommit)
            return $"Built {buildDate!.Trim()} · commit {commit!.Trim()}";
        if (hasDate)
            return $"Built {buildDate!.Trim()}";
        return $"Built commit {commit!.Trim()}";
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
