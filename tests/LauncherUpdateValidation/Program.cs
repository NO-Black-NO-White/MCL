using System.Diagnostics;
using System.IO.Compression;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text.Json;
using MCL.Services;

if (args.Length != 2)
    throw new ArgumentException("Specify the current and newer single-file MCL executables.");

var oldExecutable = Path.GetFullPath(args[0]);
var newExecutable = Path.GetFullPath(args[1]);
var current = LauncherUpdateService.ExecutableVersion(oldExecutable);
var next = LauncherUpdateService.ExecutableVersion(newExecutable);
Require(next > current, "Fixture version must be newer than the installed version.");

var root = Directory.CreateTempSubdirectory("mcl-update-validation-").FullName;
try
{
    var archivePath = Path.Combine(root, "fixture.zip");
    using (var archive = ZipFile.Open(archivePath, ZipArchiveMode.Create))
    {
        archive.CreateEntryFromFile(newExecutable, "MCL.exe");
        foreach (var (name, _) in LauncherUpdateService.Payload.Where(item => item.Entry.StartsWith("licenses/")))
        {
            using var writer = new StreamWriter(archive.CreateEntry(name).Open());
            writer.Write("Updated " + name);
        }
        using var ignored = new StreamWriter(archive.CreateEntry("../escape.txt").Open());
        ignored.Write("Must never be extracted");
    }

    var size = new FileInfo(archivePath).Length;
    await using var archiveStream = File.OpenRead(archivePath);
    var hash = Convert.ToHexString(await SHA256.HashDataAsync(archiveStream));
    var tag = $"v{next}";
    var assetName = $"MCL-{tag}-win-x64.zip";
    var releaseJson = JsonSerializer.Serialize(new
    {
        tag_name = tag, draft = false, prerelease = false,
        assets = new[] { new { name = assetName, size, digest = "sha256:" + hash } }
    });
    using var http = new HttpClient(new FixtureHandler(() => releaseJson, archivePath));
    var service = new LauncherUpdateService(http);
    var release = await service.CheckAsync(current, default) ?? throw new InvalidOperationException("New release was missed.");
    Require(release.Version == next && release.DownloadUri.Host == "github.com" && release.Size == size, "Release metadata mismatch.");
    Require(await service.CheckAsync(next, default) is null, "Equal version was offered.");
    Require(await service.CheckAsync(new Version(next.Major + 1, 0, 0), default) is null, "Downgrade was offered.");
    releaseJson = releaseJson.Replace("\"prerelease\":false", "\"prerelease\":true", StringComparison.Ordinal);
    Require(await service.CheckAsync(current, default) is null, "Prerelease was offered.");
    releaseJson = releaseJson.Replace("\"prerelease\":true", "\"prerelease\":false", StringComparison.Ordinal)
        .Replace("sha256:", "missing:", StringComparison.Ordinal);
    await RejectAsync(() => service.CheckAsync(current, default));

    var executable = Path.Combine(root, "MCL.exe");
    File.Copy(oldExecutable, executable);
    var rejected = LauncherUpdateInstaller.CreateStage(executable);
    await RejectAsync(() => service.StageAsync(release with { Sha256 = new string('0', 64) }, rejected, null, default));
    Require(!File.Exists(Path.Combine(rejected, "MCL.new")), "Package extracted before hash verification.");
    Require(LauncherUpdateInstaller.TryClean(rejected), "Could not clean the rejected update.");

    var stage = LauncherUpdateInstaller.CreateStage(executable);
    await service.StageAsync(release, stage, null, default);
    Require(!File.Exists(Path.Combine(root, "escape.txt")), "Unexpected ZIP entry escaped staging.");
    Require(LauncherUpdateService.ExecutableVersion(executable) == current, "Staging modified the installed launcher.");
    LauncherUpdateInstaller.CopyHelper(executable, stage);

    var licenses = Directory.CreateDirectory(Path.Combine(root, "licenses")).FullName;
    File.WriteAllText(Path.Combine(licenses, "Tomlyn-LICENSE.txt"), "Original license");
    var data = Directory.CreateDirectory(Path.Combine(root, "launcher data")).FullName;
    File.WriteAllText(Path.Combine(data, "keep.txt"), "Unchanged");
    var helper = new ProcessStartInfo(Path.Combine(stage, "apply.exe"));
    helper.ArgumentList.Add("--apply-launcher-update");
    helper.ArgumentList.Add(Environment.ProcessId.ToString());
    helper.ArgumentList.Add("0"); // A mismatched start time denotes the original process has exited.
    helper.ArgumentList.Add(data);
    using var child = Process.Start(helper) ?? throw new IOException("Failed to start updater fixture.");
    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(45));
    try { await child.WaitForExitAsync(timeout.Token); }
    catch (OperationCanceledException)
    {
        child.Kill();
        throw new InvalidOperationException("Updater helper did not exit. Check the Windows update result.");
    }

    try
    {
        var logs = Path.Combine(data, "logs");
        while (Directory.Exists(stage) || !Directory.Exists(logs) || !Directory.EnumerateFiles(logs).Any())
            await Task.Delay(100, timeout.Token);
        Require(LauncherUpdateService.ExecutableVersion(executable) == next, "Installed executable was not replaced.");
        Require(File.ReadAllText(Path.Combine(licenses, "Tomlyn-LICENSE.txt")) == "Updated licenses/Tomlyn-LICENSE.txt",
            "Existing license was not replaced.");
        Require(File.Exists(Path.Combine(licenses, "cloudflared-LICENSE.txt")), "Missing license was not installed.");
        Require(File.ReadAllText(Path.Combine(data, "keep.txt")) == "Unchanged", "Launcher data was overwritten.");
    }
    finally
    {
        foreach (var process in Process.GetProcessesByName("MCL"))
        {
            using (process)
            {
                if (string.Equals(process.MainModule?.FileName, executable, StringComparison.OrdinalIgnoreCase))
                {
                    process.Kill();
                    await process.WaitForExitAsync();
                }
            }
        }
    }

}
finally
{
    for (var attempt = 0; ; attempt++)
    {
        try { Directory.Delete(root, recursive: true); break; }
        catch (IOException) when (attempt < 20) { await Task.Delay(250); }
        catch (UnauthorizedAccessException) when (attempt < 20) { await Task.Delay(250); }
    }
}
Console.WriteLine("LAUNCHER_UPDATE_VALIDATION_OK");

static void Require(bool condition, string message)
{
    if (!condition) throw new InvalidOperationException(message);
}

static async Task RejectAsync(Func<Task> operation)
{
    try { await operation(); }
    catch (InvalidDataException) { return; }
    throw new InvalidOperationException("Invalid update was accepted.");
}

sealed class FixtureHandler(Func<string> json, string archivePath) : HttpMessageHandler
{
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var content = request.RequestUri?.Host == "api.github.com"
            ? (HttpContent)new StringContent(json())
            : new StreamContent(File.OpenRead(archivePath));
        return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = content });
    }
}
