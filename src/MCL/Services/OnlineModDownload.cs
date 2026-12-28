using System.Net;
using System.Net.Http;
using System.Security.Cryptography;

namespace MCL.Services;

internal static class OnlineModDownload
{
    internal const long MaxJarBytes = 512L * 1024 * 1024;

    internal static HttpClient CreateClient() => new(new SocketsHttpHandler
    {
        AllowAutoRedirect = false,
        ConnectTimeout = TimeSpan.FromSeconds(12),
        PooledConnectionLifetime = TimeSpan.FromMinutes(5)
    }) { Timeout = Timeout.InfiniteTimeSpan };

    internal static Uri Validate(OnlineModFile file, Func<Uri, bool> allowed, int hashLength)
    {
        if (file.DownloadIssue is { } issue) throw new InvalidDataException(issue);
        if (file.Size is < 1 or > MaxJarBytes || !ModpackPaths.IsHex(hashLength == 128 ? file.Sha512 : file.Sha1, hashLength)
            || !file.FileName.EndsWith(".jar", StringComparison.OrdinalIgnoreCase) || file.FileName.Contains('/')
            || !Uri.TryCreate(file.Url, UriKind.Absolute, out var uri) || !allowed(uri))
            throw new InvalidDataException("文件地址、大小或校验信息无效。");
        ModpackPaths.Relative(file.FileName);
        return uri;
    }

    internal static bool IsHttps(Uri uri) => uri.Scheme == "https" && uri.IsDefaultPort && uri.UserInfo.Length == 0 && uri.Fragment.Length == 0;

    internal static async Task<string> DownloadAsync(HttpClient http, OnlineModFile file, string destination,
        Func<Uri, bool> allowed, bool useSha512, CancellationToken ct)
    {
        var uri = Validate(file, allowed, useSha512 ? 128 : 40);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromMinutes(4));
        for (var redirects = 0; ; redirects++)
        {
            using var response = await http.GetAsync(uri, HttpCompletionOption.ResponseHeadersRead, timeout.Token).ConfigureAwait(false);
            if (response.StatusCode is HttpStatusCode.MovedPermanently or HttpStatusCode.Redirect or HttpStatusCode.SeeOther
                or HttpStatusCode.TemporaryRedirect or HttpStatusCode.PermanentRedirect)
            {
                if (redirects >= 4 || response.Headers.Location is not { } location)
                    throw new IOException("下载地址的跳转无效。");
                uri = location.IsAbsoluteUri ? location : new Uri(uri, location);
                if (!allowed(uri)) throw new InvalidDataException("下载地址跳转到未授权的文件服务器。");
                continue;
            }
            response.EnsureSuccessStatusCode();
            if (response.Content.Headers.ContentLength is { } length && length != file.Size)
                throw new InvalidDataException($"文件大小与平台记录不一致：{file.FileName}");
            await using var input = await response.Content.ReadAsStreamAsync(timeout.Token).ConfigureAwait(false);
            using var sha512 = IncrementalHash.CreateHash(HashAlgorithmName.SHA512);
            using var sha1 = useSha512 ? null : IncrementalHash.CreateHash(HashAlgorithmName.SHA1);
            await using var output = new FileStream(destination, FileMode.CreateNew, FileAccess.Write, FileShare.None, 65536, useAsync: true);
            await ModpackImportService.CopyAsync(input, output, MaxJarBytes, file.Size, sha512, sha1, timeout.Token).ConfigureAwait(false);
            var journalHash = Convert.ToHexString(sha512.GetHashAndReset());
            var actual = sha1 is null ? journalHash : Convert.ToHexString(sha1.GetHashAndReset());
            if (!actual.Equals(useSha512 ? file.Sha512 : file.Sha1, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException($"文件校验失败：{file.FileName}");
            await output.FlushAsync(timeout.Token).ConfigureAwait(false);
            output.Flush(flushToDisk: true);
            return journalHash;
        }
    }
}
