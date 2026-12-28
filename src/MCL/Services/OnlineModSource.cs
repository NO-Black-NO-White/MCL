using System.Text.Json.Serialization;
using MCL.Models;

namespace MCL.Services;

internal sealed record OnlineModTarget(string Minecraft, string Loader)
{
    internal static OnlineModTarget? For(GameVersion version)
    {
        if (version is not { IsValid: true, ModpackName: not null, ModpackLoader: { } loader, ModpackMinecraft: { } minecraft })
            return null;
        if (loader.StartsWith("Forge ", StringComparison.Ordinal))
            return ModpackPaths.IsForgeVersion(minecraft, loader[6..]) ? new(minecraft, "forge") : null;
        return ModpackPaths.IsLoaderVersion(loader) ? new(minecraft, "fabric") : null;
    }

    internal bool Supports(OnlineModVersion version) => version.GameVersions.Contains(Minecraft, StringComparer.Ordinal)
        && version.Loaders.Contains(Loader, StringComparer.Ordinal)
        && AllowsClient(version.Environment);

    internal static bool AllowsClient(string? environment) =>
        environment is not ("server_only" or "dedicated_server_only" or "server_only_client_unsupported");
}

internal sealed record OnlineModProject(string ProjectId, string Title, string Description, string? ClientSide,
    string[]? Environment, string? IconUrl)
{
    [JsonIgnore] public Uri? Icon => Uri.TryCreate(IconUrl, UriKind.Absolute, out var uri) && uri.Scheme == "https"
        && (uri.Host == "cdn.modrinth.com" || CurseForgeClient.IsCdn(uri))
        && uri.IsDefaultPort && uri.UserInfo.Length == 0 ? uri : null;
}
internal sealed record OnlineModSearch(OnlineModProject[] Hits, int TotalHits)
{
    internal const int PageSize = 20;
}
internal sealed record OnlineModDependency(string? ProjectId, string? VersionId, string? FileName, string DependencyType);
internal sealed record OnlineModFile([property: JsonPropertyName("filename")] string FileName, string Url, long Size,
    bool Primary, Dictionary<string, string> Hashes, string? FileType)
{
    [JsonIgnore] public string Sha512 => Hashes.GetValueOrDefault("sha512") ?? "";
    [JsonIgnore] public string Sha1 => Hashes.GetValueOrDefault("sha1") ?? "";
    [JsonIgnore] internal string? DownloadIssue { get; init; }
}

internal interface IOnlineModSource
{
    string Name { get; }
    bool UsesFingerprints { get; }
    Task<OnlineModSearch> SearchAsync(OnlineModTarget target, string query, int offset, CancellationToken ct);
    Task<OnlineModVersion[]> VersionsAsync(OnlineModTarget target, string project, CancellationToken ct);
    Task<OnlineModVersion> VersionAsync(string versionId, CancellationToken ct);
    Task<Dictionary<string, OnlineModVersion>> IdentifyAsync(IEnumerable<OnlineModPlanner.LocalMod> mods, CancellationToken ct);
    Uri ValidateFile(OnlineModFile file);
    Task<string> DownloadAsync(OnlineModFile file, string destination, CancellationToken ct);
}

internal sealed record OnlineModVersion(string Id, string ProjectId, string Name, string VersionNumber,
    string VersionType, DateTimeOffset DatePublished, string[] GameVersions, string[] Loaders, string? Environment,
    OnlineModDependency[] Dependencies, OnlineModFile[] Files)
{
    [JsonIgnore] public string Label => $"{VersionNumber} · {VersionType switch { "release" => "正式版", "beta" => "测试版", _ => "预览版" }}";
    internal OnlineModFile? Jar
    {
        get
        {
            var files = Files.Where(file => file.FileType is null or "unknown"
                && file.FileName.EndsWith(".jar", StringComparison.OrdinalIgnoreCase)).ToArray();
            return files.FirstOrDefault(file => file.Primary) ?? (files.Length == 1 ? files[0] : null);
        }
    }
}
