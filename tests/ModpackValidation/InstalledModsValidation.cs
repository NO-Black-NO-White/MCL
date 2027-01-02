using System.IO.Compression;
using MCL.Services;

internal static class InstalledModsValidation
{
    internal static void Run(string root)
    {
        var runtime = Path.Combine(root, "managed-mods");
        var folder = Directory.CreateDirectory(Path.Combine(runtime, "mods")).FullName;
        var jar = Path.Combine(folder, "sample.jar");
        using (var zip = ZipFile.Open(jar, ZipArchiveMode.Create))
        {
            Write(zip, "fabric.mod.json", """{"id":"sample","name":"样例模组","version":"2.5"}""");
            Write(zip, "META-INF/mods.toml", "[[mods]]\nmodId='sample'\ndisplayName='Forge 样例'\nversion='${file.jarVersion}'");
            Write(zip, "META-INF/neoforge.mods.toml", "[[mods]]\nmodId='neo_sample'\ndisplayName='NeoForge 样例'\nversion='4.2'");
            Write(zip, "quilt.mod.json", """{"quilt_loader":{"id":"quilt_sample","metadata":{"name":"Quilt 样例"},"version":"5.3"}}""");
            Write(zip, "META-INF/MANIFEST.MF", "Manifest-Version: 1.0\r\nImplementation-Version: 3.\r\n 1\r\n\r\n");
        }
        var original = File.ReadAllBytes(jar);
        File.WriteAllText(Path.Combine(folder, "broken.jar"), "invalid zip");
        File.WriteAllText(Path.Combine(folder, "notes.txt"), "ignore");
        var mods = InstalledMods.Read(runtime, "fabric", default);
        if (mods.Count != 2 || !mods.Any(mod => mod.Name == "broken" && mod.Version == "未知版本"))
            throw new Exception("Missing metadata must fall back to the mod filename.");
        var item = mods.Single(mod => mod.Name == "样例模组" && mod.Version == "2.5");
        if (!InstalledMods.Read(runtime, "forge", default).Any(mod => mod.Name == "Forge 样例" && mod.Version == "3.1"))
            throw new Exception("Forge version must be read from the JAR manifest.");
        if (InstalledMods.ReadMetadata(jar, "neoforge") is not ("NeoForge 样例", "4.2", ["neo_sample"])
            || InstalledMods.ReadMetadata(jar, "quilt") is not ("Quilt 样例", "5.3", ["quilt_sample"]))
            throw new Exception("NeoForge and Quilt must supply the IDs used by conflict detection.");
        try { InstalledMods.Toggle(runtime, item, true); throw new Exception("Read-only toggle succeeded."); }
        catch (InvalidOperationException) { }
        var disabled = InstalledMods.Toggle(runtime, item, false);
        if (File.Exists(jar) || !InstalledMods.Read(runtime, "fabric", default).Contains(disabled))
            throw new Exception("Disabled mod did not survive reopening.");
        File.WriteAllText(jar, "conflict");
        try { InstalledMods.Toggle(runtime, disabled, false); throw new Exception("Restore overwrote another file."); }
        catch (IOException) { }
        if (File.ReadAllText(jar) != "conflict") throw new Exception("Conflict file changed.");
        File.Delete(jar);
        if (InstalledMods.Toggle(runtime, disabled, false) != item || !original.SequenceEqual(File.ReadAllBytes(jar)))
            throw new Exception("Restore must preserve original data.");
        Console.WriteLine("PASS mod management metadata, fallback, read-only mode, disable, collision and restore");
    }

    private static void Write(ZipArchive zip, string path, string content)
    {
        using var writer = new StreamWriter(zip.CreateEntry(path).Open());
        writer.Write(content);
    }
}
