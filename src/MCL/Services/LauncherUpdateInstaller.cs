using System.Diagnostics;
using System.Windows;

namespace MCL.Services;

internal static class LauncherUpdateInstaller
{
    private const string StagePrefix = ".mcl-update-";
    private const string HelperName = "apply.exe";

    internal static string CreateStage(string executable)
    {
        var stage = Path.Combine(Path.GetDirectoryName(executable)!, StagePrefix + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(stage);
        return stage;
    }

    internal static void CopyHelper(string executable, string stage) =>
        File.Copy(executable, Path.Combine(stage, HelperName), overwrite: true);

    internal static void StartHelper(string stage, string dataDirectory)
    {
        var helper = Path.Combine(stage, HelperName);
        using var current = Process.GetCurrentProcess();
        var start = new ProcessStartInfo(helper);
        start.ArgumentList.Add("--apply-launcher-update");
        start.ArgumentList.Add(current.Id.ToString());
        start.ArgumentList.Add(current.StartTime.ToUniversalTime().Ticks.ToString());
        start.ArgumentList.Add(dataDirectory);
        using var process = Process.Start(start) ?? throw new IOException("无法启动更新助手。");
    }

    internal static void RunHelper(string[] args)
    {
        var helper = Environment.ProcessPath!;
        var stage = Path.GetDirectoryName(helper)!;
        if (args.Length != 4 || !int.TryParse(args[1], out var parentId) || !long.TryParse(args[2], out var startedAt)
            || !IsStageName(Path.GetFileName(stage)) || Path.GetFileName(helper) != HelperName
            || !LauncherUpdateService.IsSingleFile) return;

        var directory = Path.GetDirectoryName(stage)!;
        var executable = Path.Combine(directory, "MCL.exe");
        var canRestartOld = false;
        try
        {
            WaitForParent(parentId, startedAt);
            RejectReparsePoint(stage);
            using var updateLock = new FileStream(Path.Combine(directory, ".mcl-update.lock"),
                FileMode.OpenOrCreate, FileAccess.Write, FileShare.None, 1, FileOptions.DeleteOnClose);
            RejectReparsePoint(executable);
            if (LauncherUpdateService.ExecutableVersion(executable) != LauncherUpdateService.CurrentVersion)
                throw new IOException("启动器已在另一个窗口中更新，请重新打开 MCL。");

            canRestartOld = true;
            var changed = new List<(string Target, string? Backup)>();
            try
            {
                var licenses = Directory.CreateDirectory(Path.Combine(directory, "licenses"));
                RejectReparsePoint(licenses.FullName);
                foreach (var (entry, staged) in LauncherUpdateService.Payload)
                {
                    var source = Path.Combine(stage, staged);
                    var target = Path.Combine(directory, entry);
                    RejectReparsePoint(source);
                    var backup = Path.Combine(stage, staged + ".previous");
                    if (File.Exists(target))
                    {
                        RejectReparsePoint(target);
                        File.Replace(source, target, backup);
                        changed.Add((target, backup));
                    }
                    else
                    {
                        File.Move(source, target);
                        changed.Add((target, null));
                    }
                }
                Restart(executable, args[3], stage);
            }
            catch
            {
                canRestartOld = false;
                foreach (var (target, backup) in Enumerable.Reverse(changed))
                {
                    if (backup is null) File.Delete(target);
                    else File.Move(backup, target, overwrite: true);
                }
                canRestartOld = true;
                throw;
            }
        }
        catch (Exception ex)
        {
            var recovery = canRestartOld ? "" : $"\n\n如需恢复，可检查更新目录：{stage}";
            MessageBox.Show($"更新未完成。若有其他 MCL 窗口，请关闭后重试。\n\n{ex.Message}{recovery}",
                "MCL 启动器更新", MessageBoxButton.OK, MessageBoxImage.Warning);
            if (canRestartOld)
            {
                try { Restart(executable, args[3], stage); }
                catch (Exception restartError)
                {
                    MessageBox.Show($"请手动打开 MCL。\n\n{restartError.Message}", "MCL 启动器更新");
                }
            }
        }
    }

    private static void WaitForParent(int parentId, long startedAt)
    {
        Process parent;
        try { parent = Process.GetProcessById(parentId); }
        catch (ArgumentException) { return; }
        using (parent)
        {
            if (parent.HasExited || parent.StartTime.ToUniversalTime().Ticks != startedAt) return;
            if (!parent.WaitForExit(30000)) throw new IOException("等待原启动器退出超时。");
        }
    }

    private static void Restart(string executable, string dataDirectory, string stage)
    {
        var start = new ProcessStartInfo(executable) { WorkingDirectory = Path.GetDirectoryName(executable)! };
        start.ArgumentList.Add("--data-dir");
        start.ArgumentList.Add(dataDirectory);
        start.ArgumentList.Add("--cleanup-launcher-update");
        start.ArgumentList.Add(Path.GetFileName(stage));
        using var process = Process.Start(start) ?? throw new IOException("无法重新打开启动器。");
    }

    internal static async Task CleanAfterRestartAsync(string stageName)
    {
        if (!IsStageName(stageName) || LauncherUpdateService.PortableExecutable is not { } executable) return;
        var stage = Path.Combine(Path.GetDirectoryName(executable)!, stageName);
        for (var attempt = 0; attempt < 20; attempt++)
        {
            if (TryClean(stage)) return;
            await Task.Delay(500).ConfigureAwait(false);
        }
    }

    internal static bool TryClean(string stage)
    {
        try
        {
            if (!Directory.Exists(stage)) return true;
            RejectReparsePoint(stage);
            // The running helper is locked until it exits. Retain its backups until then.
            File.Delete(Path.Combine(stage, HelperName));
            File.Delete(Path.Combine(stage, "package.zip"));
            foreach (var (_, staged) in LauncherUpdateService.Payload)
            {
                File.Delete(Path.Combine(stage, staged));
                File.Delete(Path.Combine(stage, staged + ".previous"));
            }
            Directory.Delete(stage);
            return true;
        }
        catch (IOException) { return false; }
        catch (UnauthorizedAccessException) { return false; }
    }

    private static bool IsStageName(string name) => name.StartsWith(StagePrefix, StringComparison.Ordinal)
        && Guid.TryParseExact(name.AsSpan(StagePrefix.Length), "N", out _);

    private static void RejectReparsePoint(string path)
    {
        if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
            throw new IOException("更新路径包含重解析点，请将 MCL 解压到普通文件夹后重试。");
    }
}
