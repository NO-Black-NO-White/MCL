using System.Security.Cryptography;

namespace MCL.Services;

internal sealed record ModInstallEntry(OnlineModVersion Version, OnlineModFile File, string? InstalledFile, bool IsMain)
{
    internal string Description => $"{(IsMain ? "主模组" : "必需前置")} · {Version.Name} · {Version.VersionNumber}"
        + (InstalledFile is null ? $" · 下载 {File.FileName}" : $" · 沿用 {InstalledFile}");
}

internal sealed record ModInstallPlan(OnlineModTarget Target, IReadOnlyList<ModInstallEntry> Entries,
    IReadOnlyList<string> Conflicts, Dictionary<string, string> Inventory)
{
    internal IEnumerable<ModInstallEntry> Downloads => Entries.Where(entry => entry.InstalledFile is null);
}

internal sealed class OnlineModPlanner(IOnlineModSource client, OnlineModTarget target, string runtime)
{
    private const int ProjectLimit = 64;

    internal async Task<ModInstallPlan> PlanAsync(OnlineModVersion root, CancellationToken ct)
    {
        ModInstallTransaction.RecoverIfNeeded(runtime);
        var inventory = await ScanAsync(runtime, target, ct, client.UsesFingerprints).ConfigureAwait(false);
        var snapshots = inventory.ToDictionary(item => item.Mod.FileName, item => item.Hash, StringComparer.OrdinalIgnoreCase);
        var known = await client.IdentifyAsync(inventory.Where(item => item.Mod.Enabled), ct).ConfigureAwait(false);
        var active = inventory.Where(item => item.Mod.Enabled && known.ContainsKey(item.Hash))
            .Select(item => (item.Mod, Version: known[item.Hash])).ToArray();
        var activeVersions = active.Select(item => item.Version).DistinctBy(version => version.Id).ToArray();

        var versions = new Dictionary<string, OnlineModVersion[]>();
        var exact = new Dictionary<string, OnlineModVersion> { [root.Id] = root };
        var hints = new Dictionary<string, OnlineModVersion>();
        var conflicts = new HashSet<string>(StringComparer.Ordinal);
        Dictionary<string, OnlineModVersion> chosen = new();
        for (var attempt = 0; attempt < 12; attempt++)
        {
            ct.ThrowIfCancellationRequested();
            conflicts.Clear();
            chosen = new Dictionary<string, OnlineModVersion>();
            var pending = new Queue<OnlineModVersion>();
            var pins = new Dictionary<string, List<OnlineModVersion>>();
            Pin(root);
            Add(root);
            while (pending.TryDequeue(out var parent))
            {
                foreach (var dependency in parent.Dependencies.Where(dependency => dependency.DependencyType == "required"))
                {
                    ct.ThrowIfCancellationRequested();
                    if (dependency.VersionId is { Length: > 0 } id)
                    {
                        if (!exact.TryGetValue(id, out var version))
                        {
                            if (exact.Count + versions.Count >= 2 * ProjectLimit) throw TooManyDependencies();
                            version = await client.VersionAsync(id, ct).ConfigureAwait(false);
                            if (version.Id != id || dependency.ProjectId is { Length: > 0 } projectId && version.ProjectId != projectId)
                                throw new InvalidDataException($"{client.Name} 返回的前置模组身份与声明不一致。");
                            exact[id] = version;
                        }
                        if (dependency.ProjectId is { Length: > 0 } pinnedProject && pinnedProject != version.ProjectId)
                            throw new InvalidDataException($"{client.Name} 前置版本不属于声明的项目。");
                        Pin(version);
                        Add(version);
                    }
                    else if (dependency.ProjectId is { Length: > 0 } project)
                    {
                        if (chosen.ContainsKey(project)) continue;
                        if (!pins.TryGetValue(project, out var pinned) || pinned.Count != 1)
                            pinned = null;
                        var version = pinned?.FirstOrDefault()
                            ?? hints.GetValueOrDefault(project)
                            ?? activeVersions.FirstOrDefault(item => item.ProjectId == project && target.Supports(item));
                        if (version is null)
                        {
                            if (!versions.TryGetValue(project, out var available))
                            {
                                if (exact.Count + versions.Count >= 2 * ProjectLimit) throw TooManyDependencies();
                                available = await client.VersionsAsync(target, project, ct).ConfigureAwait(false);
                                versions[project] = available;
                            }
                            version = available.FirstOrDefault();
                        }
                        if (version is null) conflicts.Add($"{parent.Name} 的必需前置 {project} 没有适配当前实例的可安装版本。");
                        else Add(version);
                    }
                    else conflicts.Add($"{parent.Name} 要求 {dependency.FileName ?? "未命名的文件"}，{client.Name} 未提供可验证的前置版本。");
                }
            }

            var next = pins.Where(pair => pair.Value.Count == 1 && pair.Key != root.ProjectId)
                .ToDictionary(pair => pair.Key, pair => pair.Value[0]);
            var staleChoice = chosen.Any(pair => hints.TryGetValue(pair.Key, out var hint) && hint.Id == pair.Value.Id
                && !next.ContainsKey(pair.Key) && !pins.ContainsKey(pair.Key) && pair.Key != root.ProjectId);
            var needsPinnedVersion = next.Any(pair => chosen.TryGetValue(pair.Key, out var selected) && selected.Id != pair.Value.Id);
            if (staleChoice || needsPinnedVersion)
            {
                // An exact dependency discovered later can change the earlier choice and its transitive dependencies.
                hints = next;
                if (attempt == 11) conflicts.Add("必需前置的版本要求无法稳定匹配，请选择主模组的其他版本。");
                continue;
            }

            foreach (var (project, demands) in pins)
                if (demands.Count > 1)
                    conflicts.Add($"{demands[0].Name}（{project}）同时被要求使用不同版本：{string.Join("、", demands.Select(version => version.VersionNumber))}。");
            break;

            void Pin(OnlineModVersion version)
            {
                if (!pins.TryGetValue(version.ProjectId, out var list)) pins[version.ProjectId] = list = [];
                if (list.All(item => item.Id != version.Id)) list.Add(version);
            }

            void Add(OnlineModVersion version)
            {
                if (chosen.ContainsKey(version.ProjectId)) return;
                if (chosen.Count >= ProjectLimit) throw TooManyDependencies();
                if (!target.Supports(version))
                {
                    conflicts.Add($"{version.Name} {version.VersionNumber} 与当前 Minecraft 或加载器不兼容。");
                    return;
                }
                chosen.Add(version.ProjectId, version);
                pending.Enqueue(version);
            }
        }

        var entries = new List<ModInstallEntry>();
        var destinations = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var version in chosen.Values)
        {
            var file = version.Jar;
            if (file is null)
            {
                conflicts.Add($"{version.Name} {version.VersionNumber} 没有可确定的发布 JAR。");
                continue;
            }
            var matching = inventory.Where(item => file.Sha512.Length != 0
                ? item.Hash.Equals(file.Sha512, StringComparison.OrdinalIgnoreCase)
                : file.Sha1.Length != 0 && string.Equals(item.Sha1, file.Sha1, StringComparison.OrdinalIgnoreCase)).ToArray();
            var reused = matching.FirstOrDefault(item => item.Mod.Enabled)?.Mod.FileName;
            var others = active.Where(item => item.Version.ProjectId == version.ProjectId && item.Version.Id != version.Id)
                .Select(item => $"{item.Mod.FileName}（{item.Version.VersionNumber}）").ToArray();
            if (others.Length > 0)
                conflicts.Add($"{version.Name} 已启用了其他版本 {string.Join("、", others)}。请先在「已安装」中停用旧版，或改选对应版本。");
            if (matching.Count(item => item.Mod.Enabled) > 1)
                conflicts.Add($"{version.Name} 有多个相同的已启用文件，请先在「已安装」中处理重复项。");
            if (reused is null)
            {
                try { client.ValidateFile(file); }
                catch (InvalidDataException ex) { conflicts.Add($"{version.Name}：{ex.Message}"); }
                if (matching.Any(item => !item.Mod.Enabled))
                    conflicts.Add($"{version.Name} 的相同文件已停用，可在「已安装」中恢复。");
                if (!destinations.Add(file.FileName) || inventory.Any(item => item.Mod.Enabled && item.Mod.FileName.Equals(file.FileName, StringComparison.OrdinalIgnoreCase)))
                    conflicts.Add($"文件名 {file.FileName} 已被其他模组占用。请先处理同名文件。");
            }
            entries.Add(new(version, file, reused, version.ProjectId == root.ProjectId));
        }

        var versionsInUse = chosen.Values.Concat(activeVersions).DistinctBy(version => version.Id).ToArray();
        foreach (var version in versionsInUse)
        foreach (var exclusion in version.Dependencies.Where(dependency => dependency.DependencyType == "incompatible"))
        foreach (var other in versionsInUse.Where(other => other.Id != version.Id && Matches(exclusion, other)))
        {
            if (chosen.ContainsKey(version.ProjectId) || chosen.ContainsKey(other.ProjectId))
                conflicts.Add($"{client.Name} 标注不兼容：{version.Name} {version.VersionNumber} 与 {other.Name} {other.VersionNumber}。");
        }
        var filesInUse = entries.Select(entry => entry.File.FileName).Concat(inventory
            .Where(item => item.Mod.Enabled).Select(item => item.Mod.FileName)).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var version in chosen.Values)
        foreach (var exclusion in version.Dependencies.Where(dependency => dependency.DependencyType == "incompatible"
            && string.IsNullOrEmpty(dependency.ProjectId) && string.IsNullOrEmpty(dependency.VersionId)))
            if (exclusion.FileName is { } name && filesInUse.Contains(name))
                conflicts.Add($"{client.Name} 标注不兼容：{version.Name} 与文件 {name}。");

        return new ModInstallPlan(target, entries, conflicts.ToArray(), snapshots);
    }

    private static bool Matches(OnlineModDependency dependency, OnlineModVersion version) =>
        dependency.VersionId is { Length: > 0 } id ? version.Id == id : version.ProjectId == dependency.ProjectId;

    private static InvalidDataException TooManyDependencies() => new("必需前置过多，请检查选中的项目和版本。");

    internal static async Task<List<LocalMod>> ScanAsync(string runtime, OnlineModTarget target, CancellationToken ct,
        bool fingerprints = false)
    {
        var folder = ModpackPaths.SafeTarget(runtime, "mods");
        var mods = InstalledMods.Read(runtime, target.Loader == "forge", ct);
        var result = new List<LocalMod>(mods.Count);
        foreach (var mod in mods)
        {
            ct.ThrowIfCancellationRequested();
            await using var input = new FileStream(ModpackPaths.SafeTarget(folder, mod.FileName), FileMode.Open, FileAccess.Read,
                FileShare.Read, 65536, FileOptions.Asynchronous | FileOptions.SequentialScan);
            if (fingerprints && input.Length <= OnlineModDownload.MaxJarBytes)
            {
                var identity = await CurseForgeFingerprint.ReadAsync(input, ct).ConfigureAwait(false);
                result.Add(new(mod, identity.Sha512, identity.Sha1, identity.Fingerprint));
            }
            else result.Add(new(mod, Convert.ToHexString(await SHA512.HashDataAsync(input, ct).ConfigureAwait(false)).ToLowerInvariant()));
        }
        return result;
    }

    internal sealed record LocalMod(InstalledMod Mod, string Hash, string? Sha1 = null, uint? Fingerprint = null);
}
