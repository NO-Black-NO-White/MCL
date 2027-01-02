using System.Text.RegularExpressions;
using MCL.Models;

namespace MCL.Services;

internal static partial class ModpackPaths
{
    internal const string InstanceKey = "mclModpack";
    internal const string FabricMain = "net.fabricmc.loader.impl.launch.knot.KnotClient";
    internal const string LegacyFabricMain = "net.fabricmc.loader.launch.knot.KnotClient";
    internal const string VanillaMain = "net.minecraft.client.main.Main";
    internal const string ForgeMain = "cpw.mods.bootstraplauncher.BootstrapLauncher";
    internal const string ForgeBootstrap = "net.minecraftforge.bootstrap.ForgeBootstrap";
    internal const string ForgeModLauncher = "cpw.mods.modlauncher.Launcher";
    internal const string NeoForgeMain = "net.neoforged.fml.startup.Client";
    internal const string QuiltMain = "org.quiltmc.loader.impl.launch.knot.KnotClient";
    internal static bool IsForgeVersion(string? minecraft, string? forge)
    {
        if (!IsGameVersion(minecraft) || !IsLoaderVersion(forge) || !Version.TryParse(forge, out var loader)) return false;
        var game = Version.Parse(minecraft!);
        return minecraft switch
        {
            "1.16.5" => loader.Major == 36,
            "1.20.1" => loader.Major == 47,
            _ => game >= new Version(1, 18) && loader.Major >= 38
        };
    }
    internal static bool IsNeoForgeVersion(string? minecraft, string? loader)
    {
        if (!IsGameVersion(minecraft) || !IsExtendedLoaderVersion(loader)) return false;
        var version = Version.Parse(minecraft!);
        var patch = Math.Max(0, version.Build);
        if (version.Major >= 26)
            return loader!.StartsWith($"{version.Major}.{version.Minor}.{patch}.", StringComparison.Ordinal);
        return version.Major == 1 && version >= new Version(1, 20, 2)
            && loader!.StartsWith($"{version.Minor}.{patch}.", StringComparison.Ordinal);
    }
    internal static bool IsNeoForgeMain(string? main) => main is ForgeMain or NeoForgeMain;
    internal static bool IsForgeMain(string? main) => main is ForgeMain or ForgeBootstrap or ForgeModLauncher;
    internal static bool IsGameVersion(string? value) => value is { Length: <= 32 }
        && GameVersionPattern().IsMatch(value) && Version.TryParse(value, out var v)
        && v.Major >= 1 && (v.Major != 1 || v.Minor >= 13);
    internal static bool IsLoaderVersion(string? value) => value is { Length: <= 32 } && GameVersionPattern().IsMatch(value);
    internal static bool IsExtendedLoaderVersion(string? value) =>
        value is { Length: <= 48 } && ExtendedVersionPattern().IsMatch(value);
    internal static bool IsHex(string? value, int length) => value?.Length == length && value.All(Uri.IsHexDigit);
    internal static bool IsAllowedJvmArgument(string argument) => argument is
        "-XX:+UnlockDiagnosticVMOptions" or "-XX:-UseBASE64Intrinsics" or "-DFabricMcEmu= net.minecraft.client.main.Main ";

    internal static string BaseDirectory(string version, string sha1, bool cached) =>
        cached ? $".mcl-base-versions/{version}/{sha1.ToLowerInvariant()}" : $"versions/{version}";

    internal static string Relative(string value)
    {
        if (string.IsNullOrWhiteSpace(value) || value.Length > 512 || value.Contains('\\'))
            throw new InvalidDataException("整合包含有无效的文件路径。");
        foreach (var part in value.Split('/'))
        {
            if (part.Length == 0 || part.Length > 255 || part is "." or ".." || part.EndsWith('.') || part.EndsWith(' ')
                || part.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 || part.Any(char.IsControl) || DeviceName().IsMatch(part))
                throw new InvalidDataException("整合包含有无效的文件路径。");
        }
        return value;
    }

    internal static string SafeTarget(string root, string relative)
    {
        var target = MinecraftMetadata.SafePath(root, Relative(relative));
        for (string? path = target; path is not null; path = Path.GetDirectoryName(path))
        {
            try
            {
                if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
                    throw new IOException("整合包目录不能使用符号链接或目录联接。请选择普通文件夹。");
            }
            catch (FileNotFoundException) { }
            catch (DirectoryNotFoundException) { }
        }
        return target;
    }

    internal static string LibraryPath(string coordinate)
    {
        if (coordinate.Length > 160 || !CoordinatePattern().IsMatch(coordinate))
            throw new InvalidDataException("加载器依赖坐标无效。");
        return Relative(MinecraftMetadata.MavenPath(coordinate));
    }

    internal static void CheckInstance(string id, string? parent, string? mainClass, ModpackInstance data)
    {
        if (!id.StartsWith("pack-", StringComparison.Ordinal) || data.Format != 1 || string.IsNullOrWhiteSpace(data.Name)
            || data.Name.Length > 120 || data.Name.Any(char.IsControl) || !IsGameVersion(data.Minecraft)
            || parent != (data.UsesCachedBase ? null : data.Minecraft) || !IsHex(data.BaseSha1, 40)
            || data.Libraries is null || data.JvmArguments is null)
            throw new InvalidDataException("整合包实例配置无效，请重新导入。");
        if (data.Forge is not null || data.NeoForge is not null)
        {
            var valid = data.NeoForge is not null
                ? data.Forge is null && IsNeoForgeVersion(data.Minecraft, data.NeoForge) && IsNeoForgeMain(mainClass)
                : IsForgeVersion(data.Minecraft, data.Forge) && IsForgeMain(mainClass);
            if (!valid || data.Fabric is not null || data.Quilt is not null
                || !IsHex(data.ForgeProfileSha256, 64) || data.Libraries.Length != 0 || data.JvmArguments.Length != 0)
                throw new InvalidDataException($"{(data.NeoForge is null ? "Forge" : "NeoForge")} 实例配置无效，请重新导入。");
            return;
        }
        if (data.ForgeProfileSha256 is not null) throw new InvalidDataException("整合包加载器配置无效。");
        if (data.Fabric is null && data.Quilt is null)
        {
            if (mainClass != VanillaMain || data.Libraries.Length != 0 || data.JvmArguments.Length != 0)
                throw new InvalidDataException("原版整合包配置无效，请重新导入。");
            return;
        }
        var validProfile = data.Quilt is not null
            ? data.Fabric is null && IsExtendedLoaderVersion(data.Quilt) && mainClass == QuiltMain
            : IsLoaderVersion(data.Fabric) && mainClass is FabricMain or LegacyFabricMain;
        if (!validProfile
            || data.Libraries.Length is < 1 or > 64 || data.JvmArguments.Length > 3
            || !data.JvmArguments.All(IsAllowedJvmArgument))
            throw new InvalidDataException($"{(data.Quilt is null ? "Fabric" : "Quilt")} 实例配置无效，请重新导入。");
        foreach (var library in data.Libraries)
        {
            if (library is null || library.Coordinate is null || !IsHex(library.Sha1, 40))
                throw new InvalidDataException("整合包实例缺少加载器依赖校验信息。");
            _ = LibraryPath(library.Coordinate);
        }
    }

    [GeneratedRegex(@"\A\d+\.\d+(?:\.\d+){0,2}\z", RegexOptions.CultureInvariant)]
    private static partial Regex GameVersionPattern();

    [GeneratedRegex(@"\A\d+\.\d+(?:\.\d+){0,2}(?:-[A-Za-z0-9]+(?:[.-][A-Za-z0-9]+)*)?\z", RegexOptions.CultureInvariant)]
    private static partial Regex ExtendedVersionPattern();

    [GeneratedRegex(@"\A[A-Za-z0-9_]+(?:\.[A-Za-z0-9_]+)*:[A-Za-z0-9_.-]+:[A-Za-z0-9_.+\-]+\z", RegexOptions.CultureInvariant)]
    private static partial Regex CoordinatePattern();

    [GeneratedRegex(@"\A(CON|PRN|AUX|NUL|COM[1-9¹²³]|LPT[1-9¹²³])(?:\.|\z)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex DeviceName();
}
