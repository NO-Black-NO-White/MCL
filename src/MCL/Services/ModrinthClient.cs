using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text.Json;

namespace MCL.Services;

internal sealed class ModrinthClient(HttpClient http) : IOnlineModSource
{
    private const int MetadataLimit = 16 * 1024 * 1024;
    private const string Api = "https://api.modrinth.com/v2/";
    private static readonly JsonSerializerOptions Json = new() { PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower };
    internal static readonly ModrinthClient Shared = new(OnlineModDownload.CreateClient());
    public string Name => "Modrinth";
    public bool UsesFingerprints => false;

    public async Task<OnlineModSearch> SearchAsync(OnlineModTarget target, string query, int offset, CancellationToken ct)
    {
        string[][] facets = [["project_type:mod"], [$"versions:{target.Minecraft}"], [$"categories:{target.Loader}"]];
        var filters = Uri.EscapeDataString(JsonSerializer.Serialize(facets));
        var result = await GetAsync<OnlineModSearch>(
            $"search?query={Uri.EscapeDataString(query)}&facets={filters}&limit={OnlineModSearch.PageSize}&offset={offset}", ct).ConfigureAwait(false);
        return result with
        {
            Hits = result.Hits.Where(project => project.ClientSide != "unsupported"
                && (project.Environment is not { Length: > 0 } environments || environments.Any(OnlineModTarget.AllowsClient))).ToArray()
        };
    }

    public async Task<OnlineModVersion[]> VersionsAsync(OnlineModTarget target, string project, CancellationToken ct)
    {
        var versions = await GetAsync<OnlineModVersion[]>($"project/{Id(project)}/version?loaders={Filter(target.Loader)}"
            + $"&game_versions={Filter(target.Minecraft)}&include_changelog=false", ct).ConfigureAwait(false);
        return versions.Where(version => version.ProjectId == project && target.Supports(version) && version.Jar is not null)
            .OrderByDescending(version => version.VersionType == "release")
            .ThenByDescending(version => version.DatePublished).ToArray();
    }

    public Task<OnlineModVersion> VersionAsync(string versionId, CancellationToken ct) =>
        GetAsync<OnlineModVersion>($"version/{Id(versionId)}", ct);

    public async Task<Dictionary<string, OnlineModVersion>> IdentifyAsync(IEnumerable<OnlineModPlanner.LocalMod> mods, CancellationToken ct)
    {
        var result = new Dictionary<string, OnlineModVersion>(StringComparer.OrdinalIgnoreCase);
        foreach (var batch in mods.Select(mod => mod.Hash).Distinct(StringComparer.OrdinalIgnoreCase).Chunk(100))
        {
            using var request = Request(HttpMethod.Post, new Uri(Api + "version_files"));
            request.Content = JsonContent.Create(new { hashes = batch, algorithm = "sha512" });
            var matches = await SendAsync<Dictionary<string, OnlineModVersion>>(request, ct).ConfigureAwait(false);
            foreach (var (hash, version) in matches) result[hash] = version;
        }
        return result;
    }

    public Uri ValidateFile(OnlineModFile file) => OnlineModDownload.Validate(file, IsCdn, 128);

    public Task<string> DownloadAsync(OnlineModFile file, string destination, CancellationToken ct) =>
        OnlineModDownload.DownloadAsync(http, file, destination, IsCdn, useSha512: true, ct);

    private static bool IsCdn(Uri uri) => OnlineModDownload.IsHttps(uri) && uri.Host == "cdn.modrinth.com";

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
