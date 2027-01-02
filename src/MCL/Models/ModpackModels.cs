namespace MCL.Models;

public sealed record ModpackPreview(
    string ArchivePath, string ArchiveHash, string Name, string Version,
    string Minecraft, string? Fabric, int RequiredFiles, int OptionalFiles, long DownloadBytes,
    string? Forge = null, bool CurseForge = false, bool MclShare = false,
    string? NeoForge = null, string? Quilt = null)
{
    public string LoaderText => ModpackLoader.Label(Forge, Fabric, NeoForge, Quilt) ?? "原版";
}

public sealed record ModpackInstallResult(string InstanceId, string Name, int RequiredJava);

internal sealed record FabricLibrary(string Coordinate, string Sha1);
internal sealed record FabricProfile(string MainClass, FabricLibrary[] Libraries, string[] Jvm);
internal sealed record LocalAppearanceLaunch(string ModJar, string? EmptyModsFolder, string? FabricFolder, FabricProfile? Fabric);
internal sealed record ModpackInstance(
    int Format, string Name, string PackVersion, string Minecraft, string BaseSha1,
    string? Fabric, FabricLibrary[] Libraries, string[] JvmArguments, bool UsesCachedBase = false,
    string? Forge = null, string? ForgeProfileSha256 = null, string? NeoForge = null,
    string? Quilt = null);

internal static class ModpackLoader
{
    internal static string? Label(string? forge, string? fabric, string? neoForge, string? quilt) =>
        neoForge is not null ? $"NeoForge {neoForge}"
        : forge is not null ? $"Forge {forge}"
        : quilt is not null ? $"Quilt {quilt}"
        : fabric is not null ? $"Fabric {fabric}" : null;

    // Older catalog entries and callers represent Fabric as a bare version.
    internal static string Display(string loader) => loader.Contains(' ') ? loader : $"Fabric {loader}";
}
