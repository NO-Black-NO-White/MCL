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
            Write(zip, "META-INF/MANIFEST.MF", "Manifest-Version: 1.0\r\nImplementation-Version: 3.\r\n 1\r\n\r\n");
        }
        var original = File.ReadAllBytes(jar);
        File.WriteAllText(Path.Combine(folder, "broken.jar"), "invalid zip");
        File.WriteAllText(Path.Combine(folder, "notes.txt"), "ignore");
        var mods = InstalledMods.Read(runtime, false, default);
        if (mods.Count != 2 || !mods.Any(mod => mod.Name == "broken" && mod.Version == "未知版本"))
            throw new Exception("Missing metadata must fall back to the mod filename.");
        var item = mods.Single(mod => mod.Name == "样例模组" && mod.Version == "2.5");
        if (!InstalledMods.Read(runtime, true, default).Any(mod => mod.Name == "Forge 样例" && mod.Version == "3.1"))
            throw new Exception("Forge version must be read from the JAR manifest.");
        try { InstalledMods.Toggle(runtime, item, true); throw new Exception("Read-only toggle succeeded."); }
        catch (InvalidOperationException) { }
        var disabled = InstalledMods.Toggle(runtime, item, false);
        if (File.Exists(jar) || !InstalledMods.Read(runtime, false, default).Contains(disabled))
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
