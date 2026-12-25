namespace TezaSoe.SystemAudioRecording.Audio.MacOS;

/// <summary>
/// Groups Core Audio process objects into user-visible applications. Browser audio usually comes
/// from helper processes, so each audio process is attributed to an owning app by walking its
/// parent chain, matching its executable against running .app bundles, or matching bundle-id
/// prefixes (for example com.google.Chrome.helper belongs to com.google.Chrome).
/// </summary>
public static class AudioProcessGrouper
{
    public static IReadOnlyList<GroupedAudioApp> Group(
        IReadOnlyList<RawAudioProcess> processes,
        IReadOnlyList<RunningAppInfo> runningApps,
        int selfPid = -1)
    {
        int excludePid = selfPid > 0 ? selfPid : Environment.ProcessId;
        var processByPid = new Dictionary<int, RawAudioProcess>();
        foreach (RawAudioProcess process in processes)
        {
            if (process.Pid > 0 && !processByPid.ContainsKey(process.Pid))
                processByPid[process.Pid] = process;
        }

        var appsByPid = new Dictionary<int, RunningAppInfo>();
        var appsByBundle = new Dictionary<string, RunningAppInfo>(StringComparer.Ordinal);
        var appsByBundlePath = new List<RunningAppInfo>();
        foreach (RunningAppInfo app in runningApps)
        {
            if (app.Pid > 0 && !appsByPid.ContainsKey(app.Pid))
                appsByPid[app.Pid] = app;
            if (!string.IsNullOrEmpty(app.BundleId) && !appsByBundle.ContainsKey(app.BundleId))
                appsByBundle[app.BundleId] = app;
            if (!string.IsNullOrEmpty(app.BundlePath))
                appsByBundlePath.Add(app);
        }
        appsByBundlePath.Sort((a, b) => b.BundlePath.Length.CompareTo(a.BundlePath.Length));

        var groups = new Dictionary<string, GroupBuilder>(StringComparer.Ordinal);
        foreach (RawAudioProcess process in processByPid.Values)
        {
            if (process.Pid == excludePid)
                continue;

            Owner owner = ResolveOwner(process, processByPid, appsByPid, appsByBundle, appsByBundlePath);
            string key = !string.IsNullOrEmpty(owner.BundleId) ? owner.BundleId : $"pid:{owner.RootPid}";
            if (!groups.TryGetValue(key, out GroupBuilder? builder))
            {
                builder = new GroupBuilder(key, owner);
                groups[key] = builder;
            }
            builder.Add(process);
        }

        var result = new List<GroupedAudioApp>(groups.Count);
        foreach (GroupBuilder builder in groups.Values)
            result.Add(builder.Build());

        result.Sort((a, b) =>
        {
            int playing = b.IsPlaying.CompareTo(a.IsPlaying);
            if (playing != 0)
                return playing;
            int name = string.Compare(a.Name, b.Name, StringComparison.OrdinalIgnoreCase);
            return name != 0 ? name : string.CompareOrdinal(a.Id, b.Id);
        });
        return result;
    }

    private readonly record struct Owner(int RootPid, string BundleId, string Name);

    private static Owner ResolveOwner(
        RawAudioProcess process,
        Dictionary<int, RawAudioProcess> processByPid,
        Dictionary<int, RunningAppInfo> appsByPid,
        Dictionary<string, RunningAppInfo> appsByBundle,
        List<RunningAppInfo> appsByBundlePath)
    {
        (int rootPid, RawAudioProcess rootProcess) = WalkToRoot(process, processByPid);

        // 1. The nearest ancestor (or the process itself) that is a running application wins.
        int currentPid = process.Pid;
        var visited = new HashSet<int>();
        while (currentPid > 0 && visited.Add(currentPid) && visited.Count <= 64)
        {
            if (appsByPid.TryGetValue(currentPid, out RunningAppInfo ancestorApp) && !string.IsNullOrEmpty(ancestorApp.BundleId))
            {
                string appName = !string.IsNullOrEmpty(ancestorApp.Name) ? ancestorApp.Name : rootProcess.Name;
                return new Owner(currentPid, ancestorApp.BundleId, appName);
            }
            if (!processByPid.TryGetValue(currentPid, out RawAudioProcess current))
                break;
            currentPid = current.ParentPid;
        }

        // 2. A helper living inside an app bundle (for example Safari's WebKit content processes).
        if (!string.IsNullOrEmpty(process.ExecutablePath))
        {
            foreach (RunningAppInfo app in appsByBundlePath)
            {
                if (IsInsideBundle(process.ExecutablePath, app.BundlePath))
                {
                    string appName = !string.IsNullOrEmpty(app.Name) ? app.Name : rootProcess.Name;
                    return new Owner(app.Pid, app.BundleId, appName);
                }
            }
        }

        // 3. Bundle-id prefix match against a running app (com.google.Chrome.helper -> com.google.Chrome).
        if (!string.IsNullOrEmpty(process.BundleId))
        {
            string? bestBundleId = null;
            foreach (string bundleId in appsByBundle.Keys)
            {
                if (!IsBundleOrHelperOf(process.BundleId, bundleId))
                    continue;
                if (bestBundleId is null || bundleId.Length > bestBundleId.Length)
                    bestBundleId = bundleId;
            }
            if (bestBundleId is not null)
            {
                RunningAppInfo app = appsByBundle[bestBundleId];
                string appName = !string.IsNullOrEmpty(app.Name) ? app.Name : rootProcess.Name;
                return new Owner(app.Pid, app.BundleId, appName);
            }
        }

        // 4. No running app claims it: fall back to the top of the parent chain.
        string bundle = !string.IsNullOrEmpty(rootProcess.BundleId) ? rootProcess.BundleId : string.Empty;
        string name = !string.IsNullOrEmpty(rootProcess.Name) ? rootProcess.Name : (string.IsNullOrEmpty(bundle) ? $"Process {rootPid}" : bundle);
        return new Owner(rootPid, bundle, name);
    }

    private static (int RootPid, RawAudioProcess RootProcess) WalkToRoot(RawAudioProcess process, Dictionary<int, RawAudioProcess> processByPid)
    {
        RawAudioProcess root = process;
        var visited = new HashSet<int> { process.Pid };
        int guard = 0;
        while (root.ParentPid > 0 && guard++ < 64 && visited.Add(root.ParentPid) && processByPid.TryGetValue(root.ParentPid, out RawAudioProcess parent))
            root = parent;
        return (root.Pid, root);
    }

    internal static bool IsInsideBundle(string executablePath, string bundlePath)
    {
        if (string.IsNullOrEmpty(executablePath) || string.IsNullOrEmpty(bundlePath))
            return false;
        string trimmed = bundlePath.TrimEnd('/');
        return executablePath.Length > trimmed.Length
            && executablePath.StartsWith(trimmed, StringComparison.Ordinal)
            && executablePath[trimmed.Length] == '/';
    }

    internal static bool IsBundleOrHelperOf(string bundleId, string appBundleId)
    {
        if (string.IsNullOrEmpty(bundleId) || string.IsNullOrEmpty(appBundleId))
            return false;
        if (string.Equals(bundleId, appBundleId, StringComparison.Ordinal))
            return true;
        return bundleId.Length > appBundleId.Length
            && bundleId.StartsWith(appBundleId, StringComparison.Ordinal)
            && bundleId[appBundleId.Length] == '.';
    }

    private sealed class GroupBuilder
    {
        private readonly string _key;
        private readonly Owner _owner;
        private readonly List<RawAudioProcess> _members = [];

        public GroupBuilder(string key, Owner owner)
        {
            _key = key;
            _owner = owner;
        }

        public void Add(RawAudioProcess process) => _members.Add(process);

        public GroupedAudioApp Build()
        {
            _members.Sort((a, b) => a.Pid.CompareTo(b.Pid));
            RawAudioProcess primary = _members[0];
            foreach (RawAudioProcess member in _members)
            {
                if (member.Pid == _owner.RootPid)
                {
                    primary = member;
                    break;
                }
            }

            bool playing = _members.Any(m => m.IsRunningOutput);
            var names = new List<string>();
            foreach (RawAudioProcess member in _members)
            {
                if (!string.IsNullOrEmpty(member.Name) && !names.Contains(member.Name, StringComparer.OrdinalIgnoreCase))
                    names.Add(member.Name);
            }

            string? detail = null;
            if (_members.Count > 1)
            {
                string helperNames = string.Join(", ", names.Take(3));
                detail = $"{_members.Count} audio processes ({helperNames})";
            }

            uint[] objectIds = _members.Select(m => m.AudioObjectId).Where(id => id != 0).Distinct().ToArray();
            int[] pids = _members.Select(m => m.Pid).Where(pid => pid > 0).Distinct().ToArray();
            string displayName = !string.IsNullOrEmpty(_owner.Name)
                ? _owner.Name
                : (!string.IsNullOrEmpty(primary.Name) ? primary.Name : _key);
            return new GroupedAudioApp(
                _key,
                displayName,
                string.IsNullOrEmpty(primary.Name) ? null : primary.Name,
                _owner.RootPid > 0 ? _owner.RootPid : null,
                playing,
                detail,
                objectIds,
                pids);
        }
    }
}
