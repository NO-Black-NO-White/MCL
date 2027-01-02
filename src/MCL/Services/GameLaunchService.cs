using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using MCL.Models;

namespace MCL.Services;

public sealed class GameLaunchService(LogService log) : IDisposable
{
    private readonly object _gate = new();
    private Process? _process;
    private Process? _stopRequestedFor;
    private bool _starting;
    private bool _disposed;
    public bool IsRunning { get { lock (_gate) return _process is not null || _starting; } }
    public event Action<bool>? RunningChanged;
    internal event Action<GameVersion, LaunchProblem>? GameFailed;
    public event Action<int?>? LanPortChanged;

    public Task LaunchAsync(LauncherSettings settings, GameVersion version, JavaInstallation java, CancellationToken ct = default,
        bool joiningFriend = false)
        => LaunchVersionAsync(settings, version, java, VersionLaunchArguments.Empty, null, ct, joiningFriend);

    internal async Task LaunchVersionAsync(LauncherSettings settings, GameVersion version, JavaInstallation java,
        VersionLaunchArguments extraArguments, LocalAppearanceLaunch? appearance, CancellationToken ct, bool joiningFriend)
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_process is not null || _starting) throw new InvalidOperationException("已有一个游戏正在运行或准备启动。");
            _starting = true;
        }
        NotifyRunningChanged(true);
        string? nativeDirectory = null;
        try
        {
            var (startInfo, crashSession) = await Task.Run(() =>
            {
                if (ModrinthTarget.For(version) is not null)
                    ModInstallTransaction.RecoverIfNeeded(LocalContentArchive.RuntimeDirectory(settings.GameDirectory, version));
                var info = BuildStartInfo(settings, version, java, out nativeDirectory, ct, appearance, extraArguments);
                return (info, new GameCrashSession(info.WorkingDirectory));
            }, ct).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            var process = new Process { StartInfo = startInfo };
            try
            {
                lock (_gate)
                {
                    ObjectDisposedException.ThrowIf(_disposed, this);
                    if (!process.Start()) throw new InvalidOperationException("Java 进程未能启动。");
                    _process = process;
                    _starting = false;
                }
            }
            catch { process.Dispose(); throw; }
            log.Info($"已启动 {version.DisplayName}（本地档案：{settings.PlayerName}，内存 {settings.MemoryMb} MB）。");
            var directoryToClean = nativeDirectory;
            nativeDirectory = null;
            _ = ObserveAsync(process, version, directoryToClean, !joiningFriend, crashSession);
        }
        catch
        {
            lock (_gate) _starting = false;
            CleanNatives(nativeDirectory);
            NotifyRunningChanged(false);
            throw;
        }
    }

    internal static ProcessStartInfo BuildStartInfo(LauncherSettings settings, GameVersion version, JavaInstallation java,
        out string? nativeDirectory, CancellationToken ct,
        LocalAppearanceLaunch? appearance, VersionLaunchArguments extraArguments)
    {
        nativeDirectory = null;
        ct.ThrowIfCancellationRequested();
        if (!version.IsValid) throw new InvalidDataException(version.Issue ?? "所选版本的配置文件不完整。");
        if (!string.IsNullOrWhiteSpace(version.InheritsFrom) && version.ModpackName is null)
            throw new NotSupportedException("当前支持独立原版和由 MCL 导入的整合包。其他启动器的继承版本暂不支持。");
        if (!MinecraftMetadata.IsValidLocalPlayerName(settings.PlayerName)) throw new InvalidDataException("本地玩家名称需为 1–16 位英文字母、数字或下划线。");
        if (settings.MemoryMb is < VersionLaunchProfile.MinMemoryMb or > VersionLaunchProfile.MaxMemoryMb)
            throw new InvalidDataException("游戏内存需要在 512–65536 MB 之间。");
        if (!java.Is64Bit && settings.MemoryMb > 1536)
            throw new GameLaunchProblemException("当前 Java 为 32 位，请改用 64 位 Java 或降低分配内存。", LaunchFix.Java, version.RequiredJava);
        if (!File.Exists(java.Path)) throw new GameLaunchProblemException("找不到所选 Java，请补装或重新选择。", LaunchFix.Java, version.RequiredJava);
        var gameDirectory = Path.GetFullPath(settings.GameDirectory);
        if (!Directory.Exists(gameDirectory)) throw new GameLaunchProblemException("找不到游戏文件夹，请重新选择 .minecraft 文件夹。", LaunchFix.Settings);
        // Keep all metadata paths inside the selected game directory.
        var expectedJson = MinecraftMetadata.SafePath(Path.Combine(gameDirectory, "versions"), version.Id + "/" + version.Id + ".json");
        if (!string.Equals(expectedJson, Path.GetFullPath(version.JsonPath), StringComparison.OrdinalIgnoreCase)) throw new InvalidDataException("版本配置路径与所选游戏文件夹不一致，请重新扫描版本。");
        if (version.ModpackName is not null) ModpackPaths.SafeTarget(gameDirectory, $"versions/{version.Id}/{version.Id}.json");
        using var document = JsonDocument.Parse(File.ReadAllText(expectedJson), new JsonDocumentOptions { AllowTrailingCommas = true, CommentHandling = JsonCommentHandling.Skip, MaxDepth = 128 });
        var metadata = document.RootElement;
        var mainClass = metadata.GetProperty("mainClass").GetString();
        ModpackInstance? pack = null;
        JsonDocument? baseMetadata = null;
        var runtimeDirectory = gameDirectory;
        var versionJar = MinecraftMetadata.SafePath(Path.Combine(gameDirectory, "versions"), version.Id + "/" + version.Id + ".jar");
        if (metadata.TryGetProperty(ModpackPaths.InstanceKey, out var packJson))
        {
            pack = packJson.Deserialize<ModpackInstance>() ?? throw new InvalidDataException("整合包实例配置无效。");
            ModpackPaths.CheckInstance(version.Id, metadata.GetProperty("inheritsFrom").GetString(), mainClass, pack);
            runtimeDirectory = ModpackPaths.SafeTarget(gameDirectory, $"versions/{version.Id}/game");
            if (!Directory.Exists(runtimeDirectory)) throw new DirectoryNotFoundException("整合包的游戏目录不存在，请重新导入。");
            var versionBase = ModpackPaths.BaseDirectory(pack.Minecraft, pack.BaseSha1, pack.UsesCachedBase);
            versionJar = ModpackPaths.SafeTarget(gameDirectory, $"{versionBase}/{pack.Minecraft}.jar");
            var basePath = ModpackPaths.SafeTarget(gameDirectory, $"{versionBase}/{pack.Minecraft}.json");
            if (!File.Exists(basePath)) throw new GameLaunchProblemException("整合包的官方基础版本配置缺失。", LaunchFix.Repair);
            using var input = File.OpenRead(basePath);
            if (input.Length is < 1 or > 16 * 1024 * 1024) throw new GameLaunchProblemException("整合包的官方基础版本配置已损坏。", LaunchFix.Repair);
            var bytes = new byte[(int)input.Length];
            input.ReadExactly(bytes);
            if (!Convert.ToHexString(System.Security.Cryptography.SHA1.HashData(bytes)).Equals(pack.BaseSha1, StringComparison.OrdinalIgnoreCase))
                throw new GameLaunchProblemException("整合包的原版配置与安装时的官方清单不一致。", LaunchFix.Repair);
            baseMetadata = JsonDocument.Parse(bytes);
            metadata = baseMetadata.RootElement;
        }
        else
        {
            if (metadata.TryGetProperty("inheritsFrom", out _) || metadata.TryGetProperty("jar", out _))
                throw new NotSupportedException("当前支持独立原版和由 MCL 导入的整合包。");
            if (mainClass is not ("net.minecraft.client.main.Main" or "net.minecraft.client.Minecraft"))
                throw new NotSupportedException("这个版本的启动方式暂不支持。");
        }
        using var baseDocument = baseMetadata;
        var required = MinecraftMetadata.RequiredJava(metadata);
        if (pack is { Minecraft: "1.16.5", Forge: not null } && java.MajorVersion != 8)
            throw new GameLaunchProblemException("Minecraft 1.16.5 的 Forge 需要 Java 8。", LaunchFix.Java, 8);
        if (java.MajorVersion < required) throw new GameLaunchProblemException($"游戏需要 Java {required}，当前使用的是 Java {java.MajorVersion}。", LaunchFix.Java, required);
        if (!File.Exists(versionJar)) throw new GameLaunchProblemException("缺少游戏主文件。", LaunchFix.Repair);
        var assetsDirectory = Path.Combine(gameDirectory, "assets");
        try { MinecraftMetadata.ValidateAssets(metadata, assetsDirectory, ct); }
        catch (Exception ex) when (ex is FileNotFoundException or InvalidDataException or JsonException)
        { throw new GameLaunchProblemException("游戏资源缺失、损坏或不完整。", LaunchFix.Repair, inner: ex); }

        var libraryRoot = Path.Combine(gameDirectory, "libraries");
        var classpath = new List<string>();
        var forgeRoot = pack?.Forge is null && pack?.NeoForge is null ? null : ModpackPaths.SafeTarget(gameDirectory, $"versions/{version.Id}/.mcl-forge");
        using var forge = forgeRoot is null ? null : LoadForgeProfile(forgeRoot, pack!, mainClass);
        var forgeLibraryRoot = forgeRoot is null ? null : ModpackPaths.SafeTarget(forgeRoot, "libraries");
        var loaderLibraries = new HashSet<string>(StringComparer.Ordinal);
        if (forge is not null)
        {
            foreach (var library in forge.RootElement.GetProperty("libraries").EnumerateArray())
            {
                ct.ThrowIfCancellationRequested();
                if (!MinecraftMetadata.RulesAllow(library, java)) continue;
                var name = library.GetProperty("name").GetString()!;
                var artifact = library.GetProperty("downloads").GetProperty("artifact");
                var path = ModpackPaths.SafeTarget(forgeLibraryRoot!, artifact.GetProperty("path").GetString()!);
                if (!File.Exists(path)) throw new FileNotFoundException($"缺少加载器依赖 {name}，请重新导入整合包。", path);
                loaderLibraries.Add(LibraryIdentity(name));
                if (!classpath.Contains(path, StringComparer.OrdinalIgnoreCase)) classpath.Add(path);
            }
        }
        var fabricLibraries = appearance?.Fabric?.Libraries ?? pack?.Libraries;
        if (fabricLibraries is { Length: > 0 })
        {
            var fabricRoot = appearance?.FabricFolder ?? ModpackPaths.SafeTarget(gameDirectory, $"versions/{version.Id}");
            foreach (var library in fabricLibraries)
            {
                ct.ThrowIfCancellationRequested();
                var path = ModpackPaths.SafeTarget(fabricRoot, $".mcl-libraries/{ModpackPaths.LibraryPath(library.Coordinate)}");
                using var file = File.OpenRead(path);
                if (file.Length is < 1 or > 64 * 1024 * 1024
                    || !Convert.ToHexString(System.Security.Cryptography.SHA1.HashData(file)).Equals(library.Sha1, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException("加载器依赖损坏，请重新准备游戏文件。");
                if (pack?.Quilt is not null) loaderLibraries.Add(LibraryIdentity(library.Coordinate));
                classpath.Add(path);
            }
        }
        var nativeArchives = new List<(string Path, List<string> Exclusions)>();
        if (metadata.TryGetProperty("libraries", out var libraries))
        {
            foreach (var library in libraries.EnumerateArray())
            {
                ct.ThrowIfCancellationRequested();
                if (!MinecraftMetadata.RulesAllow(library, java)) continue;
                var name = library.GetProperty("name").GetString() ?? throw new InvalidDataException("游戏依赖缺少名称。");
                JsonElement downloads = default;
                var hasDownloads = library.TryGetProperty("downloads", out downloads);
                string? artifactPath = null;
                if (hasDownloads && downloads.TryGetProperty("artifact", out var artifact)) artifactPath = artifact.TryGetProperty("path", out var path) ? path.GetString() : MinecraftMetadata.MavenPath(name);
                else if (!hasDownloads) artifactPath = MinecraftMetadata.MavenPath(name);
                if (artifactPath is not null && !loaderLibraries.Contains(LibraryIdentity(name)))
                {
                    var fullPath = MinecraftMetadata.SafePath(libraryRoot, artifactPath);
                    if (!File.Exists(fullPath)) throw new GameLaunchProblemException($"缺少游戏依赖 {name}。", LaunchFix.Repair);
                    classpath.Add(fullPath);
                }
                if (library.TryGetProperty("natives", out var natives) && natives.TryGetProperty("windows", out var windowsNative))
                {
                    var classifier = (windowsNative.GetString() ?? "").Replace("${arch}", java.Is64Bit ? "64" : "32", StringComparison.Ordinal);
                    string nativeRelativePath;
                    if (hasDownloads && downloads.TryGetProperty("classifiers", out var classifiers) && classifiers.TryGetProperty(classifier, out var classifierArtifact))
                        nativeRelativePath = classifierArtifact.TryGetProperty("path", out var path) ? path.GetString()! : MinecraftMetadata.MavenPath(name, classifier);
                    else nativeRelativePath = MinecraftMetadata.MavenPath(name, classifier);
                    var fullPath = MinecraftMetadata.SafePath(libraryRoot, nativeRelativePath);
                    if (!File.Exists(fullPath)) throw new GameLaunchProblemException($"缺少 Windows 原生库 {name}。", LaunchFix.Repair);
                    var exclusions = new List<string>();
                    if (library.TryGetProperty("extract", out var extract) && extract.TryGetProperty("exclude", out var exclude))
                        exclusions.AddRange(exclude.EnumerateArray().Select(item => item.GetString() ?? ""));
                    nativeArchives.Add((fullPath, exclusions));
                }
            }
        }
        // Forge's installer supplies the patched client and client-extra in its own libraries.
        if (forge is null || mainClass is ModpackPaths.ForgeModLauncher or ModpackPaths.ForgeBootstrap) classpath.Add(versionJar);
        nativeDirectory = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "MCL", "natives", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(nativeDirectory);
        try
        {
            foreach (var archive in nativeArchives) MinecraftMetadata.ExtractNatives(archive.Path, nativeDirectory, archive.Exclusions, ct);
        }
        catch (Exception ex) when (ex is InvalidDataException or FileNotFoundException)
        { throw new GameLaunchProblemException("Windows 原生库缺失或损坏。", LaunchFix.Repair, inner: ex); }

        var assetsId = metadata.TryGetProperty("assetIndex", out var assetIndex) ? assetIndex.GetProperty("id").GetString()! : metadata.GetProperty("assets").GetString()!;
        var replacements = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["auth_player_name"] = settings.PlayerName,
            ["version_name"] = version.Id,
            ["game_directory"] = runtimeDirectory,
            ["assets_root"] = assetsDirectory,
            ["assets_index_name"] = assetsId,
            ["auth_uuid"] = MinecraftMetadata.OfflineUuid(settings.PlayerName),
            ["auth_access_token"] = "0",
            ["auth_session"] = "0",
            ["auth_xuid"] = "",
            ["clientid"] = "",
            ["user_type"] = "legacy",
            ["user_properties"] = "{}",
            ["version_type"] = metadata.TryGetProperty("type", out var type) ? type.GetString() ?? "release" : "release",
            ["natives_directory"] = nativeDirectory,
            ["launcher_name"] = "MCL",
            ["launcher_version"] = typeof(GameLaunchService).Assembly.GetName().Version?.ToString(3) ?? "",
            ["classpath"] = string.Join(Path.PathSeparator, classpath),
            ["classpath_separator"] = Path.PathSeparator.ToString(),
            ["library_directory"] = forgeLibraryRoot ?? libraryRoot,
            ["game_assets"] = Path.Combine(assetsDirectory, "virtual", assetsId),
            ["resolution_width"] = "854",
            ["resolution_height"] = "480"
        };
        var info = new ProcessStartInfo(java.Path)
        {
            WorkingDirectory = runtimeDirectory,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = new UTF8Encoding(false),
            StandardErrorEncoding = new UTF8Encoding(false),
            CreateNoWindow = true
        };
        info.Environment.Remove("MCL_CURSEFORGE_API_KEY");
        var jvmArguments = new List<string>();
        var gameArguments = new List<string>();
        if (metadata.TryGetProperty("arguments", out var modern))
        {
            if (modern.TryGetProperty("jvm", out var jvm)) jvmArguments.AddRange(MinecraftMetadata.ReadArguments(jvm, java));
            if (!modern.TryGetProperty("game", out var game)) throw new InvalidDataException("版本缺少游戏启动参数。");
            gameArguments.AddRange(MinecraftMetadata.ReadArguments(game, java));
        }
        else if (metadata.TryGetProperty("minecraftArguments", out var legacy)) gameArguments.AddRange(MinecraftMetadata.SplitLegacyArguments(legacy.GetString() ?? ""));
        else throw new InvalidDataException("版本缺少可识别的游戏启动参数。");
        if (!jvmArguments.Any(argument => argument.StartsWith("-Djava.library.path=", StringComparison.Ordinal))) jvmArguments.Add("-Djava.library.path=${natives_directory}");
        if (!jvmArguments.Any(argument => argument is "-cp" or "-classpath" or "--class-path")) jvmArguments.AddRange(["-cp", "${classpath}"]);
        var fabricArguments = appearance?.Fabric?.Jvm ?? pack?.JvmArguments;
        if (fabricArguments is not null) jvmArguments.AddRange(fabricArguments);
        if (forge is not null)
        {
            var arguments = forge.RootElement.GetProperty("arguments");
            jvmArguments.AddRange(MinecraftMetadata.ReadArguments(arguments.GetProperty("jvm"), java));
            gameArguments.AddRange(MinecraftMetadata.ReadArguments(arguments.GetProperty("game"), java));
        }
        // The settings value wins over any memory values bundled with local metadata.
        foreach (var argument in jvmArguments.Where(argument => !argument.StartsWith("-Xmx", StringComparison.Ordinal) && !argument.StartsWith("-Xms", StringComparison.Ordinal)))
            info.ArgumentList.Add(MinecraftMetadata.Expand(argument, replacements));
        foreach (var argument in extraArguments.Jvm) info.ArgumentList.Add(argument);
        info.ArgumentList.Add("-Xmx" + settings.MemoryMb + "M");
        // Java otherwise uses the Windows locale for redirected streams on some JDKs.
        // Current and legacy property names keep logs consistent across Java releases.
        info.ArgumentList.Add("-Dstdout.encoding=UTF-8");
        info.ArgumentList.Add("-Dstderr.encoding=UTF-8");
        info.ArgumentList.Add("-Dsun.stdout.encoding=UTF-8");
        info.ArgumentList.Add("-Dsun.stderr.encoding=UTF-8");
        if (appearance is not null)
        {
            info.ArgumentList.Add("-Dfabric.addMods=" + appearance.ModJar);
            if (appearance.EmptyModsFolder is not null) info.ArgumentList.Add("-Dfabric.modsFolder=" + appearance.EmptyModsFolder);
            if (appearance.Fabric is { } fabric) mainClass = fabric.MainClass;
        }
        if (metadata.TryGetProperty("logging", out var logging) && logging.TryGetProperty("client", out var loggingClient)
            && loggingClient.TryGetProperty("argument", out var loggingArgument) && loggingClient.TryGetProperty("file", out var loggingFile))
        {
            var configPath = MinecraftMetadata.SafePath(Path.Combine(assetsDirectory, "log_configs"), loggingFile.GetProperty("id").GetString()!);
            if (!File.Exists(configPath)) throw new GameLaunchProblemException("缺少游戏日志配置。", LaunchFix.Repair);
            replacements["path"] = configPath;
            info.ArgumentList.Add(MinecraftMetadata.Expand(loggingArgument.GetString()!, replacements));
        }
        info.ArgumentList.Add(mainClass ?? throw new InvalidDataException("版本缺少启动入口。"));
        foreach (var argument in gameArguments) info.ArgumentList.Add(MinecraftMetadata.Expand(argument, replacements));
        foreach (var argument in extraArguments.Game) info.ArgumentList.Add(argument);
        ct.ThrowIfCancellationRequested();
        return info;
    }

    private static JsonDocument LoadForgeProfile(string root, ModpackInstance pack, string? mainClass)
    {
        var loader = pack.NeoForge ?? pack.Forge!;
        var path = ModpackImportService.ForgeProfilePath(root, pack.Minecraft, loader, pack.NeoForge is not null);
        using var file = File.OpenRead(path);
        if (file.Length is < 1 or > 1024 * 1024) throw new InvalidDataException("加载器配置大小无效，请重新导入。");
        var bytes = new byte[(int)file.Length];
        file.ReadExactly(bytes);
        if (!Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(bytes)).Equals(pack.ForgeProfileSha256, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("加载器配置已变化，请重新导入整合包。");
        var profile = JsonDocument.Parse(bytes);
        try
        {
            if (ModpackImportService.ValidateForgeProfile(profile.RootElement, pack.Minecraft, loader, pack.NeoForge is not null) != mainClass)
                throw new InvalidDataException("加载器启动入口与实例配置不一致，请重新导入。");
        }
        catch { profile.Dispose(); throw; }
        return profile;
    }

    private static string LibraryIdentity(string coordinate)
    {
        var parts = coordinate.Split(':');
        return parts.Length >= 3 ? $"{parts[0]}:{parts[1]}:{(parts.Length > 3 ? parts[3] : "")}" : coordinate;
    }

    private async Task ObserveAsync(Process process, GameVersion version, string? nativeDirectory, bool observeLan,
        GameCrashSession crashSession)
    {
        try
        {
            var output = ReadOutputAsync(process.StandardOutput, observeLan, "游戏标准输出");
            var errors = ReadOutputAsync(process.StandardError, false, "游戏错误输出");
            await process.WaitForExitAsync().ConfigureAwait(false);
            await Task.WhenAll(output, errors).ConfigureAwait(false);
            bool stopped;
            lock (_gate) stopped = ReferenceEquals(_stopRequestedFor, process);
            if (stopped) log.Info("已结束游戏进程。");
            else if (process.ExitCode == 0) log.Info("游戏已正常退出。");
            else
            {
                log.Warn($"游戏已退出，退出码 {process.ExitCode}。请查看游戏日志了解原因。");
                var analysis = crashSession.Analyze(process.ExitCode, await errors.ConfigureAwait(false), await output.ConfigureAwait(false));
                var problem = analysis.Findings.Count == 0 && analysis.GeneralProblem is { } known
                    ? known : new LaunchProblem(analysis.Summary, LaunchFix.Logs);
                GameFailed?.Invoke(version, problem with { CrashAnalysis = analysis });
            }
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or ObjectDisposedException)
        {
            log.Warn("游戏日志监控已结束：" + ex.Message);
        }
        finally
        {
            lock (_gate)
            {
                if (ReferenceEquals(_process, process)) _process = null;
                if (ReferenceEquals(_stopRequestedFor, process)) _stopRequestedFor = null;
            }
            process.Dispose();
            CleanNatives(nativeDirectory);
            NotifyRunningChanged(false);
        }
    }

    private async Task<ModCrashParser> ReadOutputAsync(StreamReader reader, bool observeLan, string source)
    {
        var parser = new ModCrashParser(source);
        while (await reader.ReadLineAsync().ConfigureAwait(false) is { } line)
        {
            log.Write("GAME", line);
            parser.ReadLine(line);
            if (!observeLan || LanPortChanged is null) continue;
            var message = Regex.Match(line,
                @"^\s*(?:<log4j:Message><!\[CDATA\[|\[[^\]]{1,48}\] \[(?:Render|Server) thread/INFO\]: )(?<message>.*?)\s*(?:\]\]></log4j:Message>)?$",
                RegexOptions.CultureInvariant).Groups["message"].Value;
            var port = Regex.Match(message, @"^Started serving on ([0-9]{1,5})$", RegexOptions.CultureInvariant);
            if (port.Success && int.TryParse(port.Groups[1].Value, out var number) && number is > 0 and <= 65535)
                LanPortChanged?.Invoke(number);
            else if (message is "Stopping server" or "Stopping integrated server")
                LanPortChanged?.Invoke(null);
        }
        return parser;
    }

    public void Stop()
    {
        lock (_gate)
        {
            if (_process is null) return;
            try
            {
                if (!_process.HasExited)
                {
                    log.Info("正在停止本启动器启动的游戏进程。");
                    _process.Kill(entireProcessTree: true);
                    _stopRequestedFor = _process;
                }
            }
            catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception) { log.Warn("无法停止游戏：" + ex.Message); }
        }
    }

    private static void CleanNatives(string? directory)
    {
        if (directory is null) return;
        var root = Path.GetFullPath(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "MCL", "natives")) + Path.DirectorySeparatorChar;
        var target = Path.GetFullPath(directory);
        if (!target.StartsWith(root, StringComparison.OrdinalIgnoreCase)) return;
        try { if (Directory.Exists(target)) Directory.Delete(target, recursive: true); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    private void NotifyRunningChanged(bool running)
    {
        if (RunningChanged is null) return;
        foreach (Action<bool> handler in RunningChanged.GetInvocationList())
        {
            try { handler(running); } catch { /* A UI subscriber must not interrupt process cleanup. */ }
        }
    }

    public void Dispose()
    {
        // Closing the launcher never terminates a running game.
        lock (_gate) _disposed = true;
        RunningChanged = null;
        GameFailed = null;
        LanPortChanged = null;
    }
}
