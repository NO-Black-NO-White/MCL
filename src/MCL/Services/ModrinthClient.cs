using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using MCL.Models;

namespace MCL.Services;

internal sealed record ModrinthTarget(string Minecraft, string Loader)
{
    internal static ModrinthTarget? For(GameVersion version)
    {
        if (version is not { IsValid: true, ModpackName: not null, ModpackLoader: { } loader, ModpackMinecraft: { } minecraft })
            return null;
        if (loader.StartsWith("Forge ", StringComparison.Ordinal))
            return ModpackPaths.IsForgeVersion(minecraft, loader[6..]) ? new(minecraft, "forge") : null;
        if (loader.StartsWith("NeoForge ", StringComparison.Ordinal))
            return ModpackPaths.IsNeoForgeVersion(minecraft, loader[9..]) ? new(minecraft, "neoforge") : null;
        if (loader.StartsWith("Quilt ", StringComparison.Ordinal))
            return ModpackPaths.IsExtendedLoaderVersion(loader[6..]) ? new(minecraft, "quilt") : null;
        return ModpackPaths.IsLoaderVersion(loader) ? new(minecraft, "fabric") : null;
    }

    internal bool Supports(ModrinthVersion version) => version.GameVersions.Contains(Minecraft, StringComparer.Ordinal)
        && version.Loaders.Contains(Loader, StringComparer.Ordinal)
        && AllowsClient(version.Environment);

    internal static bool AllowsClient(string? environment) =>
        environment is not ("server_only" or "dedicated_server_only" or "server_only_client_unsupported");
}

internal sealed record ModrinthProject(string ProjectId, string Title, string Description, string? ClientSide,
    string[]? Environment, string? IconUrl)
{
    [JsonIgnore] public Uri? Icon => Uri.TryCreate(IconUrl, UriKind.Absolute, out var uri) && uri.Scheme == "https"
        && uri.Host == "cdn.modrinth.com" && uri.IsDefaultPort && uri.UserInfo.Length == 0 ? uri : null;
}
internal sealed record ModrinthSearch(ModrinthProject[] Hits, int TotalHits);
internal sealed record ModrinthDependency(string? ProjectId, string? VersionId, string? FileName, string DependencyType);
internal sealed record ModrinthFile([property: JsonPropertyName("filename")] string FileName, string Url, long Size,
    bool Primary, Dictionary<string, string> Hashes, string? FileType)
{
    [JsonIgnore] public string Sha512 => Hashes.GetValueOrDefault("sha512") ?? "";
}

internal sealed record ModrinthVersion(string Id, string ProjectId, string Name, string VersionNumber,
    string VersionType, DateTimeOffset DatePublished, string[] GameVersions, string[] Loaders, string? Environment,
    ModrinthDependency[] Dependencies, ModrinthFile[] Files)
{
    [JsonIgnore] public string Label => $"{VersionNumber} · {VersionType switch { "release" => "正式版", "beta" => "测试版", _ => "预览版" }}";
    internal ModrinthFile? Jar
    {
        get
        {
            var files = Files.Where(file => file.FileType is null or "unknown"
                && file.FileName.EndsWith(".jar", StringComparison.OrdinalIgnoreCase)).ToArray();
            return files.FirstOrDefault(file => file.Primary) ?? (files.Length == 1 ? files[0] : null);
        }
    }
}

internal sealed class ModrinthClient(HttpClient http)
{
    internal const int PageSize = 20;
    internal const long MaxJarBytes = 512L * 1024 * 1024;
    private const int MetadataLimit = 16 * 1024 * 1024;
    private const string Api = "https://api.modrinth.com/v2/";
    private static readonly JsonSerializerOptions Json = new() { PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower };
    internal static readonly ModrinthClient Shared = new(new HttpClient(new SocketsHttpHandler
    {
        AllowAutoRedirect = false,
        ConnectTimeout = TimeSpan.FromSeconds(12),
        PooledConnectionLifetime = TimeSpan.FromMinutes(5)
    }) { Timeout = Timeout.InfiniteTimeSpan });

    internal async Task<ModrinthSearch> SearchAsync(ModrinthTarget target, string query, int offset, CancellationToken ct)
    {
        string[][] facets = [["project_type:mod"], [$"versions:{target.Minecraft}"], [$"categories:{target.Loader}"]];
        var filters = Uri.EscapeDataString(JsonSerializer.Serialize(facets));
        var result = await GetAsync<ModrinthSearch>(
            $"search?query={Uri.EscapeDataString(query)}&facets={filters}&limit={PageSize}&offset={offset}", ct).ConfigureAwait(false);
        return result with
        {
            Hits = result.Hits.Where(project => project.ClientSide != "unsupported"
                && (project.Environment is not { Length: > 0 } environments || environments.Any(ModrinthTarget.AllowsClient))).ToArray()
        };
    }

    internal async Task<ModrinthVersion[]> VersionsAsync(ModrinthTarget target, string project, CancellationToken ct)
    {
        var versions = await GetAsync<ModrinthVersion[]>($"project/{Id(project)}/version?loaders={Filter(target.Loader)}"
            + $"&game_versions={Filter(target.Minecraft)}&include_changelog=false", ct).ConfigureAwait(false);
        return versions.Where(version => version.ProjectId == project && target.Supports(version) && version.Jar is not null)
            .OrderByDescending(version => version.VersionType == "release")
            .ThenByDescending(version => version.DatePublished).ToArray();
    }

    internal Task<ModrinthVersion> VersionAsync(string versionId, CancellationToken ct) =>
        GetAsync<ModrinthVersion>($"version/{Id(versionId)}", ct);

    internal async Task<Dictionary<string, ModrinthVersion>> IdentifyAsync(IEnumerable<string> hashes, CancellationToken ct)
    {
        var result = new Dictionary<string, ModrinthVersion>(StringComparer.OrdinalIgnoreCase);
        foreach (var batch in hashes.Distinct(StringComparer.OrdinalIgnoreCase).Chunk(100))
        {
            using var request = Request(HttpMethod.Post, new Uri(Api + "version_files"));
            request.Content = JsonContent.Create(new { hashes = batch, algorithm = "sha512" });
            var matches = await SendAsync<Dictionary<string, ModrinthVersion>>(request, ct).ConfigureAwait(false);
            foreach (var (hash, version) in matches) result[hash] = version;
        }
        return result;
    }

    internal static Uri ValidateFile(ModrinthFile file)
    {
        if (file.Size is < 1 or > MaxJarBytes || !ModpackPaths.IsHex(file.Sha512, 128)
            || !file.FileName.EndsWith(".jar", StringComparison.OrdinalIgnoreCase) || file.FileName.Contains('/')
            || !Uri.TryCreate(file.Url, UriKind.Absolute, out var uri) || uri.Scheme != "https"
            || uri.Host != "cdn.modrinth.com" || !uri.IsDefaultPort || uri.UserInfo.Length != 0 || uri.Fragment.Length != 0)
            throw new InvalidDataException("Modrinth 文件地址、大小或校验信息无效。");
        ModpackPaths.Relative(file.FileName);
        return uri;
    }

    internal async Task DownloadAsync(ModrinthFile file, string destination, CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromMinutes(4));
        using var request = Request(HttpMethod.Get, ValidateFile(file));
        using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        if (response.Content.Headers.ContentLength is { } length && length != file.Size)
            throw new InvalidDataException($"文件大小与 Modrinth 记录不一致：{file.FileName}");
        await using var input = await response.Content.ReadAsStreamAsync(timeout.Token).ConfigureAwait(false);
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA512);
        await using var output = new FileStream(destination, FileMode.CreateNew, FileAccess.Write, FileShare.None, 65536, useAsync: true);
        await ModpackImportService.CopyAsync(input, output, MaxJarBytes, file.Size, hash, null, timeout.Token).ConfigureAwait(false);
        if (!Convert.ToHexString(hash.GetHashAndReset()).Equals(file.Sha512, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException($"文件 SHA-512 校验失败：{file.FileName}");
        await output.FlushAsync(timeout.Token).ConfigureAwait(false);
        output.Flush(flushToDisk: true);
    }

    private async Task<T> GetAsync<T>(string path, CancellationToken ct)
    {
        using var request = Request(HttpMethod.Get, new Uri(Api + path));
        return await SendAsync<T>(request, ct).ConfigureAwait(false);
    }

    private async Task<T> SendAsync<T>(HttpRequestMessage request, CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(25));
        using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token).ConfigureAwait(false);
        if (response.StatusCode == HttpStatusCode.TooManyRequests) throw new IOException("Modrinth 查询过于频繁，请稍后重试。");
        response.EnsureSuccessStatusCode();
        await using var input = await response.Content.ReadAsStreamAsync(timeout.Token).ConfigureAwait(false);
        using var buffer = new MemoryStream();
        await ModpackImportService.CopyAsync(input, buffer, MetadataLimit, null, null, null, timeout.Token).ConfigureAwait(false);
        buffer.Position = 0;
        return JsonSerializer.Deserialize<T>(buffer, Json) ?? throw new InvalidDataException("Modrinth 返回了空的查询结果。");
    }

    private static HttpRequestMessage Request(HttpMethod method, Uri uri)
    {
        var request = new HttpRequestMessage(method, uri);
        var version = typeof(ModrinthClient).Assembly.GetName().Version?.ToString(3) ?? "0.9.3";
        request.Headers.UserAgent.ParseAdd($"NO-Black-NO-White/MCL-{version} (https://github.com/NO-Black-NO-White/MCL)");
        return request;
    }

    private static string Id(string value) => value is { Length: > 0 and <= 64 } && value.All(char.IsAsciiLetterOrDigit)
        ? value : throw new InvalidDataException("Modrinth 项目或版本编号无效。");

    private static string Filter(string value) => Uri.EscapeDataString(JsonSerializer.Serialize(new[] { value }));
}
