using System.Buffers;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.IO.Compression;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace MCL.Services;

internal sealed record LauncherRelease(Version Version, Uri DownloadUri, long Size, string Sha256);

internal sealed class LauncherUpdateService(HttpClient http)
{
    private const string Repository = "NO-Black-NO-White/MCL";
    private const long MaxPackageSize = 512L * 1024 * 1024;

    internal static readonly (string Entry, string Staged)[] Payload =
    [
        ("licenses/cloudflared-LICENSE.txt", "cloudflared.txt"),
        ("licenses/Tomlyn-LICENSE.txt", "Tomlyn.txt"),
        ("MCL.exe", "MCL.new")
    ];

    internal static Version CurrentVersion
    {
        get
        {
            var version = typeof(LauncherUpdateService).Assembly.GetName().Version!;
            return new Version(version.Major, version.Minor, version.Build);
        }
    }

    [UnconditionalSuppressMessage("SingleFile", "IL3000", Justification = "The empty location identifies the bundled executable.")]
    internal static bool IsSingleFile => typeof(LauncherUpdateService).Assembly.Location.Length == 0;

    internal static string? PortableExecutable =>
        Environment.Is64BitProcess && IsSingleFile
        && Environment.ProcessPath is { } path && Path.GetFileName(path).Equals("MCL.exe", StringComparison.OrdinalIgnoreCase)
            ? path : null;

    internal static HttpClient CreateClient()
    {
        var client = new HttpClient { Timeout = TimeSpan.FromSeconds(20) };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("MCL/" + CurrentVersion);
        client.DefaultRequestHeaders.Accept.ParseAdd("application/vnd.github+json");
        return client;
    }

    internal async Task<LauncherRelease?> CheckAsync(Version currentVersion, CancellationToken cancellationToken)
    {
        using var response = await http.GetAsync($"https://api.github.com/repos/{Repository}/releases/latest", cancellationToken)
            .ConfigureAwait(false);
        if (response.StatusCode == System.Net.HttpStatusCode.NotFound) return null;
        response.EnsureSuccessStatusCode();
        using var release = JsonDocument.Parse(await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false));
        var root = release.RootElement;
        var tag = root.GetProperty("tag_name").GetString();
        if (root.GetProperty("draft").GetBoolean() || root.GetProperty("prerelease").GetBoolean()
            || tag is null || !Regex.IsMatch(tag, @"\Av[0-9]+\.[0-9]+\.[0-9]+\z")
            || !Version.TryParse(tag.AsSpan(1), out var version) || version <= currentVersion)
            return null;

        var name = $"MCL-{tag}-win-x64.zip";
        var uri = new Uri($"https://github.com/{Repository}/releases/download/{tag}/{name}");
        foreach (var asset in root.GetProperty("assets").EnumerateArray())
        {
            if (asset.GetProperty("name").GetString() != name) continue;
            if (asset.GetProperty("size").TryGetInt64(out var size) && size is > 0 and <= MaxPackageSize
                && asset.TryGetProperty("digest", out var digest) && digest.GetString() is { } hash
                && Regex.IsMatch(hash, @"\Asha256:[a-fA-F0-9]{64}\z"))
                return new LauncherRelease(version, uri, size, hash[7..]);
            break;
        }
        throw new InvalidDataException($"GitHub Release {tag} 缺少可校验的 Windows x64 更新包。");
    }

    internal async Task StageAsync(LauncherRelease release, string stage, IProgress<int>? progress, CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromMinutes(15));
        var token = timeout.Token;
        var zipPath = Path.Combine(stage, "package.zip");
        using (var response = await http.GetAsync(release.DownloadUri, HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false))
        {
            response.EnsureSuccessStatusCode();
            if (response.Content.Headers.ContentLength is { } length && length != release.Size)
                throw new InvalidDataException("更新包大小与 GitHub Release 不一致。");

            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            await using var input = await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
            await using var output = new FileStream(zipPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, useAsync: true);
            var buffer = ArrayPool<byte>.Shared.Rent(81920);
            try
            {
                long received = 0;
                var lastPercent = -1;
                int count;
                while ((count = await input.ReadAsync(buffer.AsMemory(), token).ConfigureAwait(false)) != 0)
                {
                    received += count;
                    if (received > release.Size) throw new InvalidDataException("更新包超过预期大小。");
                    hash.AppendData(buffer, 0, count);
                    await output.WriteAsync(buffer.AsMemory(0, count), token).ConfigureAwait(false);
                    var percent = (int)(100 * received / release.Size);
                    if (percent != lastPercent)
                    {
                        progress?.Report(percent);
                        lastPercent = percent;
                    }
                }
                if (received != release.Size || !Convert.ToHexString(hash.GetHashAndReset()).Equals(release.Sha256, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException("更新包 SHA-256 校验失败。");
            }
            finally { ArrayPool<byte>.Shared.Return(buffer); }
        }

        using (var zip = ZipFile.OpenRead(zipPath))
        {
            foreach (var (entryName, stagedName) in Payload)
            {
                var limit = entryName == "MCL.exe" ? MaxPackageSize : 1024 * 1024;
                var entries = zip.Entries.Where(item => item.FullName.Equals(entryName, StringComparison.OrdinalIgnoreCase)).Take(2).ToArray();
                if (entries.Length != 1 || entries[0].Length <= 0 || entries[0].Length > limit)
                    throw new InvalidDataException($"更新包中的 {entryName} 缺失或无效。");
                await using var input = entries[0].Open();
                await using var output = new FileStream(Path.Combine(stage, stagedName), FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, useAsync: true);
                await input.CopyToAsync(output, token).ConfigureAwait(false);
                if (output.Length != entries[0].Length)
                    throw new InvalidDataException($"更新包中的 {entryName} 长度不一致。");
            }
        }
        if (ExecutableVersion(Path.Combine(stage, "MCL.new")) != release.Version)
            throw new InvalidDataException("更新包内的启动器版本与 GitHub Release 不一致。");
        File.Delete(zipPath);
        token.ThrowIfCancellationRequested();
    }

    internal static Version ExecutableVersion(string path)
    {
        var info = FileVersionInfo.GetVersionInfo(path);
        return new Version(info.FileMajorPart, info.FileMinorPart, info.FileBuildPart);
    }
}
