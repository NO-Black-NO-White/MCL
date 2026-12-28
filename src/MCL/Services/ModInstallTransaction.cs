using System.Security.Cryptography;
using System.Text.Json;

namespace MCL.Services;

internal static class ModInstallTransaction
{
    private const string StageName = ".mcl-mod-install";
    private const string LockName = ".mcl-mod-install.lock";
    private const string Pending = "pending.json";
    private const string Complete = "committed.json";
    private const string Owner = "mcl-stage";
    private const string Files = "files";

    internal static void RecoverIfNeeded(string runtime)
    {
        var stage = ModpackPaths.SafeTarget(runtime, StageName);
        if (!Directory.Exists(stage)) return;
        using var lease = Lock(runtime);
        Recover(runtime, stage);
    }

    internal static async Task InstallAsync(IOnlineModSource client, string runtime, ModInstallPlan plan, Func<bool> canWrite,
        IProgress<string>? progress, CancellationToken ct)
    {
        var downloads = plan.Downloads.ToArray();
        if (plan.Conflicts.Count != 0 || downloads.Length == 0) throw new InvalidOperationException("当前安装方案没有可安装的文件。");
        EnsureCanWrite(canWrite);
        var stage = ModpackPaths.SafeTarget(runtime, StageName);
        using var lease = Lock(runtime);
        Recover(runtime, stage);
        Directory.CreateDirectory(stage);
        using (File.Open(ModpackPaths.SafeTarget(stage, Owner), FileMode.CreateNew, FileAccess.Write, FileShare.None)) { }
        var files = Directory.CreateDirectory(ModpackPaths.SafeTarget(stage, Files)).FullName;
        try
        {
            var journal = new List<JournalEntry>(downloads.Length);
            for (var index = 0; index < downloads.Length; index++)
            {
                var file = downloads[index].File;
                progress?.Report($"正在下载并校验 {index + 1}/{downloads.Length} · {file.FileName}");
                var digest = await client.DownloadAsync(file, ModPath(files, file.FileName), ct).ConfigureAwait(false);
                journal.Add(new JournalEntry(file.FileName, file.Size, digest));
            }

            progress?.Report("正在核对当前模组和安装文件…");
            var current = await OnlineModPlanner.ScanAsync(runtime, plan.Target, ct).ConfigureAwait(false);
            if (current.Count != plan.Inventory.Count || current.Any(item =>
                !plan.Inventory.TryGetValue(item.Mod.FileName, out var hash) || !hash.Equals(item.Hash, StringComparison.OrdinalIgnoreCase)))
                throw new IOException("模组文件已改变，请重新检查安装清单。");

            var enabledIds = new HashSet<string>(current.Where(item => item.Mod.Enabled).SelectMany(item => item.Mod.ModIds), StringComparer.OrdinalIgnoreCase);
            var mods = Directory.CreateDirectory(ModpackPaths.SafeTarget(runtime, "mods")).FullName;
            foreach (var entry in downloads)
            {
                ct.ThrowIfCancellationRequested();
                var name = entry.File.FileName;
                var ids = InstalledMods.ReadMetadata(ModPath(files, name), plan.Target.Loader == "forge").Ids;
                if (ids is null || ids.Length == 0) throw new InvalidDataException($"{name} 缺少适用于当前加载器的模组标识。");
                foreach (var id in ids)
                    if (!enabledIds.Add(id)) throw new IOException($"模组 ID {id} 重复（{name}）。请处理已启用的冲突模组，再重新检查安装清单。");
                if (File.Exists(ModPath(mods, name)) || Directory.Exists(ModPath(mods, name)))
                    throw new IOException($"文件名 {name} 已被占用，请重新检查安装清单。");
            }

            EnsureCanWrite(canWrite);
            var temporary = ModpackPaths.SafeTarget(stage, "pending.tmp");
            using (var output = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None, 4096, FileOptions.WriteThrough))
            {
                JsonSerializer.Serialize(output, journal);
                output.Flush(flushToDisk: true);
            }
            var pending = ModpackPaths.SafeTarget(stage, Pending);
            File.Move(temporary, pending);
            foreach (var entry in journal)
            {
                ct.ThrowIfCancellationRequested();
                File.Move(ModPath(files, entry.Name), ModPath(mods, entry.Name));
            }
            ct.ThrowIfCancellationRequested();
            File.Move(pending, ModpackPaths.SafeTarget(stage, Complete));
        }
        catch (Exception installError)
        {
            try { Recover(runtime, stage); }
            catch (Exception rollbackError) when (rollbackError is IOException or UnauthorizedAccessException or InvalidDataException)
            {
                throw new IOException($"安装未完成，恢复暂未完成。下次打开模组管理或启动实例时会重试。{rollbackError.Message}", installError);
            }
            throw;
        }
        // A completed transaction can be cleaned on the next launch if a file is temporarily in use.
        try { Recover(runtime, stage); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    private static void Recover(string runtime, string stage)
    {
        if (!Directory.Exists(stage)) return;
        if (!File.Exists(ModpackPaths.SafeTarget(stage, Owner)))
        {
            if (!Directory.EnumerateFileSystemEntries(stage).Any()) { Directory.Delete(stage); return; }
            throw new IOException("安装暂存目录存在未知文件，无法自动恢复。");
        }
        var pending = ModpackPaths.SafeTarget(stage, Pending);
        if (File.Exists(pending))
        {
            JournalEntry[] journal;
            try
            {
                using var input = File.OpenRead(pending);
                if (input.Length > 64 * 1024) throw new InvalidDataException("恢复记录过大。");
                journal = JsonSerializer.Deserialize<JournalEntry[]>(input) ?? throw new InvalidDataException("恢复记录为空。");
            }
            catch (JsonException ex) { throw new InvalidDataException("模组安装恢复记录受损。", ex); }
            if (journal.Length is < 1 or > 64 || journal.Any(entry => entry is null || entry.Size is < 1 or > OnlineModDownload.MaxJarBytes
                || !ModpackPaths.IsHex(entry.Sha512, 128)))
                throw new InvalidDataException("模组安装恢复记录无效。");

            var mods = ModpackPaths.SafeTarget(runtime, "mods");
            var files = ModpackPaths.SafeTarget(stage, Files);
            foreach (var entry in journal)
            {
                var staged = ModPath(files, entry.Name);
                var target = ModPath(mods, entry.Name);
                // A completed move removes its source. Other target files were never owned by this transaction.
                if (File.Exists(staged) || !File.Exists(target)) continue;
                using (var input = File.OpenRead(target))
                    if (input.Length != entry.Size || !Convert.ToHexString(SHA512.HashData(input)).Equals(entry.Sha512, StringComparison.OrdinalIgnoreCase))
                        throw new IOException($"部分安装文件已被其他程序修改，已保留该文件：{entry.Name}");
                Directory.CreateDirectory(files);
                File.Move(target, staged);
            }
            File.Delete(pending);
        }
        var payload = ModpackPaths.SafeTarget(stage, Files);
        if (Directory.Exists(payload)) Directory.Delete(payload, recursive: true);
        File.Delete(ModpackPaths.SafeTarget(stage, "pending.tmp"));
        File.Delete(ModpackPaths.SafeTarget(stage, Complete));
        File.Delete(ModpackPaths.SafeTarget(stage, Owner));
        Directory.Delete(stage);
    }

    private static FileStream Lock(string runtime) => new(ModpackPaths.SafeTarget(runtime, LockName), FileMode.OpenOrCreate,
        FileAccess.Write, FileShare.None, 1, FileOptions.DeleteOnClose);

    private static string ModPath(string folder, string name)
    {
        if (name.Contains('/') || !name.EndsWith(".jar", StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("模组安装文件名无效。");
        return ModpackPaths.SafeTarget(folder, name);
    }

    private static void EnsureCanWrite(Func<bool> canWrite)
    {
        if (!canWrite()) throw new InvalidOperationException("请先结束游戏或联机，再安装模组。");
    }

    internal sealed record JournalEntry(string Name, long Size, string Sha512);
}
