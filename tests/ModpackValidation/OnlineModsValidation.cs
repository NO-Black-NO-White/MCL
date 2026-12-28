using System.IO.Compression;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text.Json;
using MCL.Services;

internal static class OnlineModsValidation
{
    internal static async Task RunAsync(string root)
    {
        var runtime = Directory.CreateDirectory(Path.Combine(root, "online-mods-instance")).FullName;
        var target = new OnlineModTarget("1.20.1", "fabric");
        using var fixture = new Fixture();
        using var http = new HttpClient(fixture);
        var client = new ModrinthClient(http);
        var planner = new OnlineModPlanner(client, target, runtime);
        var mods = Path.Combine(runtime, "mods");

        var results = await client.SearchAsync(target, "test mod", 20, default);
        Require(results.Hits.Single().ProjectId == "rootmod" && fixture.RequestedExactFacets, "Search passes the instance game version and loader and excludes server-only projects.");
        var releases = await client.VersionsAsync(target, "rootmod", default);
        Require(releases.Select(item => item.Id).SequenceEqual(new[] { "rootV1", "rootBeta" }), "Version choices verify both game version and loader and prefer a release.");

        var plan = await planner.PlanAsync(releases[0], default);
        Require(plan.Conflicts.Count == 0
            && plan.Entries.Select(entry => entry.Version.Id).ToHashSet().SetEquals(["rootV1", "helperV", "libV1", "leafV"]),
            "A transitive pinned dependency takes precedence over a generic newest version; optional files are skipped.");

        fixture.CorruptFile = "leafV.jar";
        await Reject<InvalidDataException>(() => ModInstallTransaction.InstallAsync(client, runtime, plan, () => true, null, default));
        Require(!Directory.Exists(mods) && !Directory.Exists(Path.Combine(runtime, ".mcl-mod-install")),
            "A failed final download leaves no installed files or stale staging directory.");
        fixture.CorruptFile = null;
        await ModInstallTransaction.InstallAsync(client, runtime, plan, () => true, null, default);
        Require(Directory.GetFiles(mods).Length == 4, "A verified install commits the main mod and all required files.");
        var reused = await planner.PlanAsync(releases[0], default);
        Require(reused.Conflicts.Count == 0 && !reused.Downloads.Any() && reused.Entries.All(entry => entry.InstalledFile is not null),
            "Installed matching hashes satisfy the next install without downloading again.");

        var declaredConflict = await planner.PlanAsync(await client.VersionAsync("blockedV", default), default);
        Require(declaredConflict.Conflicts.Any(conflict => conflict.Contains("Modrinth 标注不兼容")), "The active mod's incompatible declaration blocks installing its declared counterpart.");
        var versionConflict = await planner.PlanAsync(await client.VersionAsync("pinClashV", default), default);
        Require(versionConflict.Conflicts.Any(conflict => conflict.Contains("不同版本")), "Conflicting exact versions appear in the plan.");

        var local = Path.Combine(mods, "kept.jar");
        File.WriteAllBytes(local, Fixture.Jar("identifier_collision"));
        var duplicate = await planner.PlanAsync(await client.VersionAsync("duplicateV", default), default);
        await Reject<IOException>(() => ModInstallTransaction.InstallAsync(client, runtime, duplicate, () => true, null, default));
        Require(File.Exists(local) && !File.Exists(Path.Combine(mods, "duplicateV.jar")),
            "Staging checks local mod IDs, including a file with no Modrinth hash match.");

        var race = await planner.PlanAsync(await client.VersionAsync("raceV", default), default);
        await File.WriteAllBytesAsync(Path.Combine(mods, "added-later.jar"), Fixture.Jar("new_user_mod"));
        await Reject<IOException>(() => ModInstallTransaction.InstallAsync(client, runtime, race, () => true, null, default));
        Require(!File.Exists(Path.Combine(mods, "raceV.jar")), "A changed instance invalidates the preview before commit.");

        var stage = Path.Combine(runtime, ".mcl-mod-install");
        Directory.CreateDirectory(Path.Combine(stage, "files"));
        File.WriteAllText(Path.Combine(stage, "mcl-stage"), "");
        var interrupted = Fixture.Jar("interrupted");
        File.WriteAllBytes(Path.Combine(mods, "interrupted.jar"), interrupted);
        File.WriteAllText(Path.Combine(stage, "pending.json"), JsonSerializer.Serialize(new[]
        {
            new ModInstallTransaction.JournalEntry("interrupted.jar", interrupted.Length, Convert.ToHexString(SHA512.HashData(interrupted)))
        }));
        ModInstallTransaction.RecoverIfNeeded(runtime);
        Require(!File.Exists(Path.Combine(mods, "interrupted.jar")) && File.Exists(local) && !Directory.Exists(stage),
            "Interrupted commits are rolled back without modifying existing JARs.");

        var forgeRuntime = Directory.CreateDirectory(Path.Combine(root, "online-forge-instance")).FullName;
        var forgeTarget = new OnlineModTarget("1.20.1", "forge");
        var forgeVersion = (await client.VersionsAsync(forgeTarget, "rootmod", default)).Single();
        var forgePlan = await new OnlineModPlanner(client, forgeTarget, forgeRuntime).PlanAsync(forgeVersion, default);
        Require(forgeVersion.Id == "rootForge" && forgePlan.Conflicts.Count == 0, "Forge selects its own compatible file.");
        await ModInstallTransaction.InstallAsync(client, forgeRuntime, forgePlan, () => true, null, default);
        Require(InstalledMods.Read(forgeRuntime, true, default).Single().ModIds.SequenceEqual(new[] { "main_mod" }),
            "An online Forge JAR is verified and committed only to its Forge instance.");
        Console.WriteLine("PASS Modrinth exact filtering, recursive dependencies, reuse, declared conflicts, duplicate IDs and recoverable installs");
    }

    private static async Task Reject<T>(Func<Task> action) where T : Exception
    {
        try { await action(); }
        catch (T) { return; }
        throw new InvalidOperationException("The online mod install should have been rejected.");
    }

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    private sealed class Fixture : HttpMessageHandler
    {
        private static readonly JsonSerializerOptions Json = new() { PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower };
        private readonly Dictionary<string, OnlineModVersion> _versions = [];
        private readonly Dictionary<string, byte[]> _files = [];
        internal bool RequestedExactFacets { get; private set; }
        internal string? CorruptFile { get; set; }

        internal Fixture()
        {
            Add("rootmod", "rootV1", "main_mod", [
                Required("library"), Required("helper", "helperV"), new("optional", null, null, "optional"),
                new("blocked", null, null, "incompatible")
            ]);
            Add("rootmod", "rootBeta", "main_mod", [], channel: "beta");
            Add("rootmod", "rootForge", "main_mod", [], loader: "forge");
            Add("rootmod", "rootWrongGame", "main_mod", [], minecraft: "1.21.1");
            Add("library", "libV2", "library_mod", []);
            Add("library", "libV1", "library_mod_old", [Required("leaf")]);
            Add("helper", "helperV", "helper_mod", [Required("library", "libV1")]);
            Add("leaf", "leafV", "leaf_mod", []);
            Add("blocked", "blockedV", "blocked_mod", []);
            Add("pinClash", "pinClashV", "pinclash", [Required("library", "libV1"), Required("library", "libV2")]);
            Add("dup", "duplicateV", "identifier_collision", []);
            Add("race", "raceV", "race_mod", []);
        }

        private static OnlineModDependency Required(string project, string? version = null) => new(project, version, null, "required");

        private void Add(string project, string id, string modId, OnlineModDependency[] dependencies,
            string minecraft = "1.20.1", string loader = "fabric", string channel = "release")
        {
            var file = id + ".jar";
            var payload = Jar(modId, id, loader);
            _files[file] = payload;
            var hashes = new Dictionary<string, string> { ["sha512"] = Convert.ToHexString(SHA512.HashData(payload)).ToLowerInvariant() };
            _versions[id] = new(id, project, id, id, channel, DateTimeOffset.UnixEpoch,
                [minecraft], [loader], null, dependencies,
                [new OnlineModFile(file, $"https://cdn.modrinth.com/data/{file}", payload.Length, true, hashes, null)]);
        }

        internal static byte[] Jar(string modId, string version = "1.0", string loader = "fabric")
        {
            using var output = new MemoryStream();
            using (var zip = new ZipArchive(output, ZipArchiveMode.Create, true))
            using (var writer = new StreamWriter(zip.CreateEntry(loader == "forge" ? "META-INF/mods.toml" : "fabric.mod.json").Open()))
            {
                if (loader == "forge") writer.Write($"[[mods]]\nmodId='{modId}'\nversion='{version}'\n");
                else writer.Write(JsonSerializer.Serialize(new { id = modId, version }));
            }
            return output.ToArray();
        }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var uri = request.RequestUri!;
            if (uri.Host == "cdn.modrinth.com")
            {
                var file = Path.GetFileName(uri.LocalPath);
                var bytes = _files[file].ToArray();
                if (file == CorruptFile) bytes[^1] ^= 1;
                return new(HttpStatusCode.OK) { Content = new ByteArrayContent(bytes) };
            }
            var path = uri.LocalPath.Split('/');
            object data;
            if (path[2] == "search")
            {
                var q = Uri.UnescapeDataString(uri.Query);
                RequestedExactFacets = q.Contains("versions:1.20.1") && q.Contains("categories:fabric")
                    && q.Contains("project_type:mod") && q.Contains("query=test mod") && q.Contains("offset=20");
                data = new OnlineModSearch([new("rootmod", "Fixture Mod", "Description", "required", ["client_or_server"], null),
                    new("serverMod", "Server", "Description", "unsupported", ["server_only"], null)], 48);
            }
            else if (path[2] == "project") data = _versions.Values.Where(version => version.ProjectId == path[3]).ToArray();
            else if (path[2] == "version") data = _versions[path[3]];
            else if (path[2] == "version_files")
            {
                using var query = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(ct));
                var hashes = query.RootElement.GetProperty("hashes").EnumerateArray().Select(value => value.GetString()).ToHashSet();
                data = _versions.Values.Where(version => hashes.Contains(version.Files[0].Sha512))
                    .ToDictionary(version => version.Files[0].Sha512);
            }
            else throw new InvalidOperationException(uri.ToString());
            return new(HttpStatusCode.OK) { Content = new StringContent(JsonSerializer.Serialize(data, Json)) };
        }
    }
}
