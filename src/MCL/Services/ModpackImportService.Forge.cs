using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;
using MCL.Models;

namespace MCL.Services;

public sealed partial class ModpackImportService
{
    private async Task<InstalledForgeProfile> InstallForgeAsync(string minecraft, string loader, bool neoForge,
        int requiredJava, string baseDirectory, string root,
        string staging, string? javaPath, IProgress<InstallProgress>? progress, CancellationToken ct)
    {
        var name = neoForge ? "NeoForge" : "Forge";
        Report(progress, $"安装 {name}", $"正在准备 {name} {loader}");
        bool SupportsJava(JavaInstallation? candidate) => candidate is { Is64Bit: true }
            && (requiredJava == 8 ? candidate.MajorVersion == 8 : candidate.MajorVersion >= requiredJava);
        var discovery = new JavaDiscovery();
        var java = string.IsNullOrWhiteSpace(javaPath) ? null : await discovery.InspectAsync(javaPath, ct).ConfigureAwait(false);
        var dataDirectory = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "MCL");
        if (!SupportsJava(java) || java!.MajorVersion != requiredJava)
        {
            var available = await discovery.FindAsync(ct, JavaRuntimeInstaller.RuntimeRoot(dataDirectory)).ConfigureAwait(false);
            java = available.FirstOrDefault(candidate => SupportsJava(candidate) && candidate.MajorVersion == requiredJava)
                ?? (SupportsJava(java) ? java : available.OrderBy(candidate => candidate.MajorVersion).FirstOrDefault(SupportsJava));
        }
        if (java is null) throw new InvalidDataException($"安装 {name} 需要 64 位 Java {requiredJava}。请在「全局设置」中选择 Java。");

        var forgeRoot = ModpackPaths.SafeTarget(staging, ".mcl-forge");
        var baseCopy = ModpackPaths.SafeTarget(forgeRoot, $"versions/{minecraft}");
        Directory.CreateDirectory(baseCopy);
        File.Copy(ModpackPaths.SafeTarget(root, $"{baseDirectory}/{minecraft}.jar"), Path.Combine(baseCopy, minecraft + ".jar"));
        File.Copy(ModpackPaths.SafeTarget(root, $"{baseDirectory}/{minecraft}.json"), Path.Combine(baseCopy, minecraft + ".json"));
        var launcherProfiles = ModpackPaths.SafeTarget(forgeRoot, "launcher_profiles.json");
        await File.WriteAllTextAsync(launcherProfiles, "{\"profiles\":{}}", ct).ConfigureAwait(false);

        var installer = ModpackPaths.SafeTarget(staging, "forge-installer.jar");
        var url = neoForge
            ? new Uri($"https://maven.neoforged.net/releases/net/neoforged/neoforge/{loader}/neoforge-{loader}-installer.jar")
            : new Uri($"https://maven.minecraftforge.net/net/minecraftforge/forge/{minecraft}-{loader}/forge-{minecraft}-{loader}-installer.jar");
        using var checksum = await GetSmallAsync(new Uri(url.AbsoluteUri + ".sha1"), 256, ct, uri => IsForgeMaven(uri, neoForge)).ConfigureAwait(false);
        using var reader = new StreamReader(checksum);
        var digest = (await reader.ReadToEndAsync(ct).ConfigureAwait(false)).Trim();
        if (!ModpackPaths.IsHex(digest, 40)) throw new InvalidDataException($"{name} 官方安装器的校验信息无效。");
        await DownloadAsync([url], installer, null, 32 * 1024 * 1024, digest, null, uri => IsForgeMaven(uri, neoForge), ct).ConfigureAwait(false);

        var profilePath = ForgeProfilePath(forgeRoot, minecraft, loader, neoForge);
        for (var attempt = 0; ; attempt++)
        {
            var (exitCode, output) = await RunForgeInstallerAsync(java.Path, installer, forgeRoot, name, ct).ConfigureAwait(false);
            if (exitCode == 0 && File.Exists(profilePath)) break;
            var transient = output.Contains("SSLHandshakeException", StringComparison.OrdinalIgnoreCase)
                || output.Contains("validate certificates", StringComparison.OrdinalIgnoreCase)
                || output.Contains("SocketTimeoutException", StringComparison.OrdinalIgnoreCase);
            if (attempt < 2 && transient)
            {
                Report(progress, $"重试安装 {name}", "安装器连接文件服务器时中断，正在重试");
                await Task.Delay(TimeSpan.FromSeconds(attempt + 1), ct).ConfigureAwait(false);
                continue;
            }
            var detail = output.Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
                .LastOrDefault(line => line.Contains("failed", StringComparison.OrdinalIgnoreCase) || line.Contains("exception", StringComparison.OrdinalIgnoreCase));
            throw new IOException($"{name} 安装器未完成客户端安装（退出码 {exitCode}）。{detail?[..Math.Min(detail.Length, 240)]}");
        }

        var bytes = File.ReadAllBytes(profilePath);
        using var profile = JsonDocument.Parse(bytes);
        var main = ValidateForgeProfile(profile.RootElement, minecraft, loader, neoForge);
        File.Delete(installer);
        File.Delete(launcherProfiles);
        File.Delete(Path.Combine(baseCopy, minecraft + ".jar"));
        File.Delete(Path.Combine(baseCopy, minecraft + ".json"));
        return new(main, Convert.ToHexString(SHA256.HashData(bytes)));
    }

    private static async Task<(int ExitCode, string Output)> RunForgeInstallerAsync(
        string javaPath, string installer, string forgeRoot, string name, CancellationToken ct)
    {
        var start = new ProcessStartInfo(javaPath)
        {
            WorkingDirectory = forgeRoot, CreateNoWindow = true, UseShellExecute = false,
            RedirectStandardOutput = true, RedirectStandardError = true
        };
        start.Environment.Remove("MCL_CURSEFORGE_API_KEY");
        foreach (var argument in new[] { "-Djava.awt.headless=true", "-Djava.net.useSystemProxies=true", "-jar", installer, "--installClient", forgeRoot })
            start.ArgumentList.Add(argument);
        using var process = Process.Start(start) ?? throw new IOException($"{name} 安装器无法启动。");
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromMinutes(12));
        var stdout = process.StandardOutput.ReadToEndAsync(timeout.Token);
        var stderr = process.StandardError.ReadToEndAsync(timeout.Token);
        try
        {
            await process.WaitForExitAsync(timeout.Token).ConfigureAwait(false);
            await Task.WhenAll(stdout, stderr).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            if (!process.HasExited) process.Kill(entireProcessTree: true);
            await process.WaitForExitAsync().ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            throw new IOException($"{name} 安装超时。请检查能否连接加载器和 Minecraft 文件服务器。");
        }
        return (process.ExitCode, stderr.Result + "\n" + stdout.Result);
    }

    private sealed record InstalledForgeProfile(string MainClass, string Sha256);

    private static string ForgeProfileId(string minecraft, string loader, bool neoForge) =>
        neoForge ? $"neoforge-{loader}" : $"{minecraft}-forge-{loader}";

    internal static string ForgeProfilePath(string root, string minecraft, string loader, bool neoForge = false)
    {
        var id = ForgeProfileId(minecraft, loader, neoForge);
        return ModpackPaths.SafeTarget(root, $"versions/{id}/{id}.json");
    }

    internal static string ValidateForgeProfile(JsonElement profile, string minecraft, string loader, bool neoForge = false)
    {
        var main = profile.GetProperty("mainClass").GetString();
        if (profile.GetProperty("id").GetString() != ForgeProfileId(minecraft, loader, neoForge)
            || profile.GetProperty("inheritsFrom").GetString() != minecraft
            || (neoForge ? !ModpackPaths.IsNeoForgeMain(main) : !ModpackPaths.IsForgeMain(main)))
            throw new InvalidDataException($"{(neoForge ? "NeoForge" : "Forge")} 客户端配置与所选版本不一致。");
        return main!;
    }

    private static bool IsForgeMaven(Uri uri, bool neoForge) => uri.Scheme == "https" && uri.IsDefaultPort
        && uri.UserInfo.Length == 0 && uri.Fragment.Length == 0
        && uri.Host == (neoForge ? "maven.neoforged.net" : "maven.minecraftforge.net");
}
