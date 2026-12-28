using System.Globalization;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text.Json;

namespace MCL.Services;

internal sealed class CurseForgeClient(HttpClient http, string apiKey) : IOnlineModSource
{
    private const string Api = "https://api.curseforge.com/v1/";
    private const int MinecraftGame = 432;
    private const int ModsClass = 6;
    private const int ApiPageSize = 50;
    private const int ApiResultLimit = 10000;
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private static readonly HttpClient SharedHttp = OnlineModDownload.CreateClient();

    internal static CurseForgeClient Create(string key) => new(SharedHttp, key);
    internal static bool ValidKey(string? value) => value is { Length: > 0 and <= 2048 }
        && value.All(character => character is >= '!' and <= '~');

    public string Name => "CurseForge";
    public bool UsesFingerprints => true;

    public async Task<OnlineModSearch> SearchAsync(OnlineModTarget target, string query, int offset, CancellationToken ct)
    {
        if (offset is < 0 or > ApiResultLimit - OnlineModSearch.PageSize)
            throw new InvalidDataException("已到达 CurseForge 的搜索分页上限。");
        var response = await SendAsync<Project[]>(HttpMethod.Get,
            $"mods/search?gameId={MinecraftGame}&classId={ModsClass}&searchFilter={Uri.EscapeDataString(query)}"
            + $"&{TargetFilter(target)}&sortField=2&sortOrder=desc&index={offset}&pageSize={OnlineModSearch.PageSize}", null, ct).ConfigureAwait(false);
        return new(response.Data.Where(IsMinecraftMod).Select(project => new OnlineModProject(
            Number(project.Id), project.Name, project.Summary, null, null, project.Logo?.ThumbnailUrl)).ToArray(),
            Math.Min(ApiResultLimit, response.Pagination?.TotalCount ?? (offset + response.Data.Length)));
    }

    public async Task<OnlineModVersion[]> VersionsAsync(OnlineModTarget target, string project, CancellationToken ct)
    {
        var projectId = ParseId(project);
        var mod = await GetProjectAsync(projectId, ct).ConfigureAwait(false);
        var versions = new List<OnlineModVersion>();
        for (var offset = 0; offset + ApiPageSize <= ApiResultLimit;)
        {
            var page = await SendAsync<ReleaseFile[]>(HttpMethod.Get,
                $"mods/{projectId}/files?{TargetFilter(target)}&index={offset}&pageSize={ApiPageSize}", null, ct).ConfigureAwait(false);
            foreach (var file in page.Data)
            {
                if (file.ModId != projectId || file.GameId != MinecraftGame || !IsJar(file)) continue;
                var version = ToVersion(file, mod.AllowModDistribution, target.Loader);
                if (target.Supports(version)) versions.Add(version);
            }

            if (page.Data.Length == 0 || page.Pagination is not { } pagination) break;
            offset += page.Data.Length;
            if (offset >= pagination.TotalCount) break;
        }
        return versions.DistinctBy(version => version.Id).OrderByDescending(version => version.VersionType == "release")
            .ThenByDescending(version => version.DatePublished).ToArray();
    }

    public async Task<OnlineModVersion> VersionAsync(string versionId, CancellationToken ct)
    {
        var id = ParseId(versionId);
        var result = await SendAsync<ReleaseFile[]>(HttpMethod.Post, "mods/files", new { fileIds = new[] { id } }, ct).ConfigureAwait(false);
        var file = result.Data.SingleOrDefault(file => file.Id == id && file.GameId == MinecraftGame && IsJar(file))
            ?? throw new InvalidDataException("CurseForge 未返回指定的模组文件。");
        var project = await GetProjectAsync(file.ModId, ct).ConfigureAwait(false);
        return ToVersion(file, project.AllowModDistribution);
    }

    public async Task<Dictionary<string, OnlineModVersion>> IdentifyAsync(IEnumerable<OnlineModPlanner.LocalMod> mods, CancellationToken ct)
    {
        var results = new Dictionary<string, OnlineModVersion>(StringComparer.OrdinalIgnoreCase);
        var byFingerprint = mods.Where(mod => mod.Fingerprint.HasValue).ToLookup(mod => (long)mod.Fingerprint!.Value);
        foreach (var batch in byFingerprint.Select(group => group.Key).Chunk(100))
        {
            var response = await SendAsync<FingerprintResult>(HttpMethod.Post, $"fingerprints/{MinecraftGame}",
                new { fingerprints = batch }, ct).ConfigureAwait(false);
            foreach (var match in response.Data.ExactMatches)
            {
                var file = match.File;
                if (file is null || file.GameId != MinecraftGame || file.ModId <= 0 || !IsJar(file)) continue;
                var sha1 = Sha1(file);
                if (!ModpackPaths.IsHex(sha1, 40)) continue;
                foreach (var local in byFingerprint[file.FileFingerprint])
                    if (string.Equals(local.Sha1, sha1, StringComparison.OrdinalIgnoreCase))
                        results[local.Hash] = ToVersion(file, allowDistribution: null);
            }
        }
        return results;
    }

    public Uri ValidateFile(OnlineModFile file) => OnlineModDownload.Validate(file, IsFileCdn, 40);

    public Task<string> DownloadAsync(OnlineModFile file, string destination, CancellationToken ct) =>
        OnlineModDownload.DownloadAsync(http, file, destination, IsFileCdn, useSha512: false, ct);

    private async Task<Project> GetProjectAsync(int id, CancellationToken ct)
    {
        var result = await SendAsync<Project>(HttpMethod.Get, $"mods/{id}", null, ct).ConfigureAwait(false);
        if (result.Data.Id != id || !IsMinecraftMod(result.Data)) throw new InvalidDataException("CurseForge 项目不是可用的 Minecraft 模组。");
        return result.Data;
    }

    private async Task<Response<T>> SendAsync<T>(HttpMethod method, string endpoint, object? body, CancellationToken ct)
    {
        if (!ValidKey(apiKey)) throw new InvalidOperationException("请先输入 CurseForge API Key。");
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(25));
        using var request = new HttpRequestMessage(method, new Uri(Api + endpoint));
        request.Headers.Add("x-api-key", apiKey);
        request.Headers.Accept.ParseAdd("application/json");
        if (body is not null) request.Content = JsonContent.Create(body);
        using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token).ConfigureAwait(false);
        if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
            throw new IOException("CurseForge 拒绝了接口请求，请检查当前 API Key 及权限。");
        if (response.StatusCode == HttpStatusCode.TooManyRequests)
            throw new IOException("CurseForge 查询过于频繁，请稍后重试。");
        response.EnsureSuccessStatusCode();
        await using var input = await response.Content.ReadAsStreamAsync(timeout.Token).ConfigureAwait(false);
        using var buffer = new MemoryStream();
        await ModpackImportService.CopyAsync(input, buffer, 16 * 1024 * 1024, null, null, null, timeout.Token).ConfigureAwait(false);
        buffer.Position = 0;
        return JsonSerializer.Deserialize<Response<T>>(buffer, Json) is { Data: not null } result ? result
            : throw new InvalidDataException("CurseForge 返回了空的查询结果。");
    }

    private static OnlineModVersion ToVersion(ReleaseFile file, bool? allowDistribution, string? filteredLoader = null)
    {
        var knownLoaderTags = new[] { "forge", "fabric", "neoforge", "quilt", "liteloader", "cauldron" };
        var tags = file.GameVersions ?? [];
        var loaders = tags.Select(tag => tag.ToLowerInvariant()).Where(knownLoaderTags.Contains).ToArray();
        if (loaders.Length == 0 && filteredLoader is not null) loaders = [filteredLoader];
        var dependencies = (file.Dependencies ?? []).Where(item => item.ModId > 0 && item.RelationType is 3 or 5)
            .Select(item => new OnlineModDependency(Number(item.ModId), null, null, item.RelationType == 3 ? "required" : "incompatible")).ToArray();
        var name = string.IsNullOrWhiteSpace(file.DisplayName) ? file.FileName : file.DisplayName;
        var issue = allowDistribution == false || string.IsNullOrWhiteSpace(file.DownloadUrl)
            ? "CurseForge 未提供可用的第三方下载地址，请在项目页获取该文件。"
            : !file.IsAvailable || file.FileStatus is not (4 or 8 or 10) ? "CurseForge 标为不可用的发布文件。" : null;
        var hashes = new Dictionary<string, string> { ["sha1"] = Sha1(file) ?? "" };
        return new(Number(file.Id), Number(file.ModId), name, Path.GetFileNameWithoutExtension(file.FileName),
            file.ReleaseType switch { 1 => "release", 2 => "beta", _ => "alpha" }, file.FileDate, tags, loaders, null, dependencies,
            [new OnlineModFile(file.FileName, file.DownloadUrl ?? "", file.FileLength, true, hashes, null) { DownloadIssue = issue }]);
    }

    private static string TargetFilter(OnlineModTarget target) => $"gameVersion={Uri.EscapeDataString(target.Minecraft)}"
        + $"&modLoaderType={(target.Loader == "forge" ? 1 : 4)}";
    private static string? Sha1(ReleaseFile file) => file.Hashes?.FirstOrDefault(hash => hash.Algo == 1)?.Value;
    private static bool IsMinecraftMod(Project project) => project.GameId == MinecraftGame && project.ClassId == ModsClass && project.IsAvailable;
    private static bool IsJar(ReleaseFile file) => file.FileName?.EndsWith(".jar", StringComparison.OrdinalIgnoreCase) == true;

    internal static bool IsCdn(Uri uri) => OnlineModDownload.IsHttps(uri)
        && uri.Host is "edge.forgecdn.net" or "media.forgecdn.net" or "mediafiles.forgecdn.net" or "mediafilez.forgecdn.net";
    private static bool IsFileCdn(Uri uri) => IsCdn(uri) && uri.AbsolutePath.StartsWith("/files/", StringComparison.Ordinal);
    private static string Number(int id) => id.ToString(CultureInfo.InvariantCulture);
    private static int ParseId(string id) => int.TryParse(id, NumberStyles.None, CultureInfo.InvariantCulture, out var value) && value > 0
        ? value : throw new InvalidDataException("CurseForge 项目或文件编号无效。");

    private sealed record Response<T>(T Data, Pagination? Pagination);
    private sealed record Pagination(int TotalCount);
    private sealed record Project(int Id, int GameId, int? ClassId, string Name, string Summary, bool IsAvailable,
        bool? AllowModDistribution, ProjectLogo? Logo);
    private sealed record ProjectLogo(string? ThumbnailUrl);
    private sealed record ReleaseFile(int Id, int GameId, int ModId, string DisplayName, string FileName, int ReleaseType,
        int FileStatus, FileHash[]? Hashes, DateTimeOffset FileDate, long FileLength, string? DownloadUrl, string[]? GameVersions,
        Relation[]? Dependencies, bool IsAvailable, long FileFingerprint);
    private sealed record FileHash(string Value, int Algo);
    private sealed record Relation(int ModId, int RelationType);
    private sealed record FingerprintResult(FingerprintMatch[] ExactMatches);
    private sealed record FingerprintMatch(ReleaseFile? File);
}
