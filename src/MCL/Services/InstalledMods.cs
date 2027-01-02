using System.IO.Compression;
using System.Text.Json;
using Tomlyn;
using Tomlyn.Model;

namespace MCL.Services;

internal sealed record InstalledMod(string JarName, string Name, string Version, bool Enabled)
{
    internal string ModIdList { get; init; } = "";
    internal string[] ModIds => ModIdList.Split('\n', StringSplitOptions.RemoveEmptyEntries);
    public string FileName => Enabled ? JarName : JarName + ".disabled";
    public string ActionText => Enabled ? "停用" : "恢复";
    public string StatusText => Enabled ? "已启用" : "已停用";
}

internal static class InstalledMods
{
    internal static List<InstalledMod> Read(string runtime, string loader, CancellationToken ct)
    {
        var folder = ModpackPaths.SafeTarget(runtime, "mods");
        var mods = new List<InstalledMod>();
        if (!Directory.Exists(folder)) return mods;
        foreach (var path in Directory.EnumerateFiles(folder))
        {
            ct.ThrowIfCancellationRequested();
            var file = Path.GetFileName(path);
            var enabled = file.EndsWith(".jar", StringComparison.OrdinalIgnoreCase);
            if (!enabled && !file.EndsWith(".jar.disabled", StringComparison.OrdinalIgnoreCase)) continue;
            ModpackPaths.SafeTarget(folder, file);
            var jar = enabled ? file : file[..^9];
            var metadata = default((string? Name, string? Version, string[]? Ids));
            try { metadata = ReadMetadata(path, loader); }
            catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or JsonException or TomlException)
            {
                // Some packs contain plain libraries or unreadable descriptors. Keep the file manageable.
            }
            mods.Add(new(jar, string.IsNullOrWhiteSpace(metadata.Name) ? Path.GetFileNameWithoutExtension(jar) : metadata.Name,
                string.IsNullOrWhiteSpace(metadata.Version) ? "未知版本" : metadata.Version, enabled)
            { ModIdList = string.Join('\n', metadata.Ids ?? []) });
        }
        return mods.OrderBy(mod => mod.Name, StringComparer.CurrentCultureIgnoreCase)
            .ThenBy(mod => mod.FileName, StringComparer.OrdinalIgnoreCase).ToList();
    }

    internal static InstalledMod Toggle(string runtime, InstalledMod mod, bool readOnly)
    {
        if (readOnly) throw new InvalidOperationException("游戏运行中，仅可查看模组。");
        if (Path.GetFileName(mod.JarName) != mod.JarName || !mod.JarName.EndsWith(".jar", StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("模组文件名无效。");
        var folder = ModpackPaths.SafeTarget(runtime, "mods");
        var next = mod with { Enabled = !mod.Enabled };
        var target = ModpackPaths.SafeTarget(folder, next.FileName);
        if (File.Exists(target)) throw new IOException("已存在同名目标文件，请打开版本文件夹核对。");
        File.Move(ModpackPaths.SafeTarget(folder, mod.FileName), target, overwrite: false);
        return next;
    }

    internal static (string? Name, string? Version, string[]? Ids) ReadMetadata(string path, string loader)
    {
        using var zip = ZipFile.OpenRead(path);
        return loader switch
        {
            "neoforge" => ReadForge(zip, "META-INF/neoforge.mods.toml"),
            "forge" => ReadForge(zip, "META-INF/mods.toml"),
            "quilt" => ReadFabric(zip, quilt: true),
            _ => ReadFabric(zip)
        };
    }

    private static (string?, string?, string[]?) ReadFabric(ZipArchive zip, bool quilt = false)
    {
        var quiltJson = quilt ? ReadText(zip, "quilt.mod.json") : null;
        var json = quiltJson ?? ReadText(zip, "fabric.mod.json");
        if (json is null) return default;
        using var document = JsonDocument.Parse(json);
        var root = document.RootElement;
        if (quiltJson is not null)
        {
            if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("quilt_loader", out var loader)
                || loader.ValueKind != JsonValueKind.Object) return default;
            root = loader;
        }
        string? Field(string key) => root.ValueKind == JsonValueKind.Object && root.TryGetProperty(key, out var item)
            && item.ValueKind == JsonValueKind.String ? item.GetString() : null;
        var id = Field("id");
        var name = quiltJson is not null && root.TryGetProperty("metadata", out var metadata)
            && metadata.ValueKind == JsonValueKind.Object && metadata.TryGetProperty("name", out var display)
            && display.ValueKind == JsonValueKind.String ? display.GetString() : Field("name");
        return (name ?? id, Field("version"), string.IsNullOrWhiteSpace(id) ? [] : [id]);
    }

    private static (string?, string?, string[]?) ReadForge(ZipArchive zip, string descriptor)
    {
        var text = ReadText(zip, descriptor) ?? (descriptor == "META-INF/neoforge.mods.toml" ? ReadText(zip, "META-INF/mods.toml") : null);
        if (text is null || !Toml.TryToModel<TomlTable>(text, out var model, out _)
            || !model.TryGetValue("mods", out var mods) || mods is not TomlTableArray { Count: > 0 } entries) return default;
        var first = entries[0];
        first.TryGetValue("displayName", out var displayName);
        first.TryGetValue("modId", out var modId);
        first.TryGetValue("version", out var declared);
        var version = declared as string;
        if (version == "${file.jarVersion}")
        {
            const string key = "Implementation-Version:";
            var manifest = ReadText(zip, "META-INF/MANIFEST.MF")?.Replace("\r\n", "\n").Replace("\n ", "");
            version = manifest?.Split('\n').TakeWhile(line => line.Length > 0)
                .FirstOrDefault(line => line.StartsWith(key, StringComparison.OrdinalIgnoreCase))?[key.Length..].Trim();
        }
        var ids = entries.Select(entry => entry.TryGetValue("modId", out var value) ? value as string : null)
            .OfType<string>().Where(id => !string.IsNullOrWhiteSpace(id)).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        return (displayName as string ?? modId as string, version, ids);
    }

    private static string? ReadText(ZipArchive zip, string path)
    {
        const int limit = 256 * 1024;
        var entry = zip.GetEntry(path);
        if (entry is null || entry.Length > limit) return null;
        using var stream = entry.Open();
        using var reader = new StreamReader(stream);
        var buffer = new char[(int)entry.Length + 1];
        var count = reader.ReadBlock(buffer, 0, buffer.Length);
        return count < buffer.Length ? new string(buffer, 0, count) : null;
    }
}
