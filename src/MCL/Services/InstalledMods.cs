using System.IO.Compression;
using System.Text.Json;
using Tomlyn;
using Tomlyn.Model;

namespace MCL.Services;

internal sealed record InstalledMod(string JarName, string Name, string Version, bool Enabled)
{
    public string FileName => Enabled ? JarName : JarName + ".disabled";
    public string ActionText => Enabled ? "停用" : "恢复";
    public string StatusText => Enabled ? "已启用" : "已停用";
}

internal static class InstalledMods
{
    internal static List<InstalledMod> Read(string runtime, bool forge, CancellationToken ct)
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
            string? name = null, version = null;
            try
            {
                using var zip = ZipFile.OpenRead(path);
                (name, version) = forge ? ReadForge(zip) : ReadFabric(zip);
            }
            catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or JsonException or TomlException)
            {
                // Some packs contain plain libraries or unreadable descriptors. Keep the file manageable.
            }
            mods.Add(new(jar, string.IsNullOrWhiteSpace(name) ? Path.GetFileNameWithoutExtension(jar) : name,
                string.IsNullOrWhiteSpace(version) ? "未知版本" : version, enabled));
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

    private static (string?, string?) ReadFabric(ZipArchive zip)
    {
        var json = ReadText(zip, "fabric.mod.json");
        if (json is null) return default;
        using var document = JsonDocument.Parse(json);
        var root = document.RootElement;
        string? Field(string key) => root.ValueKind == JsonValueKind.Object && root.TryGetProperty(key, out var item)
            && item.ValueKind == JsonValueKind.String ? item.GetString() : null;
        return (Field("name") ?? Field("id"), Field("version"));
    }

    private static (string?, string?) ReadForge(ZipArchive zip)
    {
        var text = ReadText(zip, "META-INF/mods.toml");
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
        return (displayName as string ?? modId as string, version);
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
