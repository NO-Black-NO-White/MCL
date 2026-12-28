using System.IO.Compression;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using MCL.Services;

internal static class CurseForgeOnlineValidation
{
    internal static async Task RunAsync(string root)
    {
        using var fingerprintVector = new MemoryStream(Encoding.ASCII.GetBytes("a b\nc\td\r e"));
        Require((await CurseForgeFingerprint.ReadAsync(fingerprintVector, default)).Fingerprint == 3469237630U, "CurseForge fingerprint must ignore only its ASCII whitespace bytes.");
        using var fixture = new Fixture();
        using var http = new HttpClient(fixture);
        var client = new CurseForgeClient(http, "fixture-key");
        var target = new OnlineModTarget("1.20.1", "fabric");
        var runtime = Directory.CreateDirectory(Path.Combine(root, "curseforge-online")).FullName;
        var mods = Directory.CreateDirectory(Path.Combine(runtime, "mods")).FullName;
        var planner = new OnlineModPlanner(client, target, runtime);

        var search = await client.SearchAsync(target, "example mod", 20, default);
        Require(fixture.SearchFilters && search.TotalHits == 42 && search.Hits.Single().ProjectId == "111",
            "CurseForge search must use the current game version, loader, class and page.");
        var versions = await client.VersionsAsync(target, "111", default);
        Require(fixture.FilesFilters && fixture.RequestedSecondPage && versions.Select(version => version.Id).SequenceEqual(["101", "104"]),
            "Only compatible JARs appear, including additional pages and release preference.");
        var forge = await client.VersionsAsync(new OnlineModTarget("1.20.1", "forge"), "111", default);
        Require(fixture.RequestedForge && forge.Single().Id == "102", "Forge and Fabric must resolve different compatible releases.");

        await File.WriteAllBytesAsync(Path.Combine(mods, "renamed-library.jar"), fixture.Jars[201]);
        await File.WriteAllBytesAsync(Path.Combine(mods, "old-conflict.jar"), fixture.Jars[401]);
        var blocked = await planner.PlanAsync(versions[0], default);
        Require(blocked.Conflicts.Any(issue => issue.Contains("标注不兼容", StringComparison.Ordinal)),
            "CurseForge's exact fingerprint and digest must find an active incompatible project regardless of filename.");
        Require(blocked.Entries.Select(entry => entry.Version.Id).ToHashSet().SetEquals(["101", "201", "301"])
            && blocked.Entries.Single(entry => entry.Version.Id == "201").InstalledFile == "renamed-library.jar",
            "Resolve transitive required dependencies, reusing an existing compatible file by its checksum.");

        File.Move(Path.Combine(mods, "old-conflict.jar"), Path.Combine(mods, "old-conflict.jar.disabled"));
        var plan = await planner.PlanAsync(versions[0], default);
        Require(plan.Conflicts.Count == 0 && plan.Downloads.Count() == 2, "A disabled conflict does not block installing the main mod and missing dependency.");
        fixture.CorruptFile = 301;
        await RejectAsync<InvalidDataException>(() => ModInstallTransaction.InstallAsync(client, runtime, plan, () => true, null, default));
        Require(!File.Exists(Path.Combine(mods, "root.jar")) && !Directory.Exists(Path.Combine(runtime, ".mcl-mod-install"))
            && File.Exists(Path.Combine(mods, "renamed-library.jar")), "Bad CurseForge SHA-1 leaves no new JAR or stranded transaction.");
        fixture.CorruptFile = null;
        await ModInstallTransaction.InstallAsync(client, runtime, plan, () => true, null, default);
        Require(File.Exists(Path.Combine(mods, "root.jar")) && File.Exists(Path.Combine(mods, "core.jar"))
            && File.Exists(Path.Combine(mods, "old-conflict.jar.disabled")) && fixture.Downloads.All(id => id is 101 or 301),
            "A verified CurseForge plan installs its new files only and does not send API keys to the CDN.");

        var restricted = (await client.VersionsAsync(target, "555", default)).Single();
        var restrictedPlan = await planner.PlanAsync(restricted, default);
        Require(restrictedPlan.Conflicts.Any(issue => issue.Contains("第三方下载", StringComparison.Ordinal)),
            "An author restriction blocks download even if the API still returns a URL.");
        var missingUrl = (await client.VersionsAsync(target, "666", default)).Single();
        var missingUrlPlan = await planner.PlanAsync(missingUrl, default);
        Require(missingUrlPlan.Conflicts.Any(issue => issue.Contains("第三方下载", StringComparison.Ordinal)),
            "A missing official URL is reported without constructing an alternative.");
        fixture.RejectKey = true;
        await RejectAsync<IOException>(() => client.SearchAsync(target, "", 0, default));
        Console.WriteLine("PASS CurseForge source authenticates, filters Fabric/Forge, resolves required and incompatible mods, verifies downloads and respects distribution permissions.");
    }

    private static async Task RejectAsync<T>(Func<Task> action) where T : Exception
    {
        try { await action(); }
        catch (T) { return; }
        throw new InvalidOperationException("The fixture operation should have failed.");
    }

    private static void Require(bool result, string message)
    {
        if (!result) throw new InvalidOperationException(message);
    }

    private sealed class Fixture : HttpMessageHandler
    {
        internal Dictionary<int, byte[]> Jars { get; } = [];
        private readonly Dictionary<int, FixtureFile> _files = [];
        internal List<int> Downloads { get; } = [];
        internal int? CorruptFile { get; set; }
        internal bool RejectKey { get; set; }
        internal bool SearchFilters { get; private set; }
        internal bool FilesFilters { get; private set; }
        internal bool RequestedSecondPage { get; private set; }
        internal bool RequestedForge { get; private set; }

        internal Fixture()
        {
            Add(101, 111, "root", ["1.20.1", "Fabric"], [new(222, 3), new(444, 5), new(999, 2)]);
            Add(102, 111, "forge", ["1.20.1", "Forge"], []);
            Add(103, 111, "other-game", ["1.21", "Fabric"], []);
            Add(104, 111, "beta", ["1.20.1", "Fabric"], [], release: 2);
            Add(201, 222, "library", ["1.20.1", "Fabric"], [new(333, 3)]);
            Add(301, 333, "core", ["1.20.1", "Fabric"], []);
            Add(401, 444, "conflict", ["1.20.1", "Fabric"], []);
            Add(501, 555, "restricted", ["1.20.1", "Fabric"], []);
            Add(601, 666, "no-url", ["1.20.1", "Fabric"], [], hasUrl: false);
        }

        private void Add(int id, int modId, string name, string[] gameVersions, Relation[] dependencies, int release = 1, bool hasUrl = true)
        {
            using var raw = new MemoryStream();
            using (var jar = new ZipArchive(raw, ZipArchiveMode.Create, true))
            using (var writer = new StreamWriter(jar.CreateEntry("fabric.mod.json").Open()))
                writer.Write(JsonSerializer.Serialize(new { id = name, version = "1.0" }));
            var bytes = raw.ToArray();
            using var data = new MemoryStream(bytes);
            var fingerprint = CurseForgeFingerprint.ReadAsync(data, default).GetAwaiter().GetResult();
            Jars.Add(id, bytes);
            _files.Add(id, new(id, modId, name, name + ".jar", release, gameVersions, dependencies,
                [new(fingerprint.Sha1, 1)], bytes.Length, hasUrl ? $"https://edge.forgecdn.net/files/1/{id}/{name}.jar" : null,
                fingerprint.Fingerprint));
        }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var uri = request.RequestUri!;
            var path = uri.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries);
            if (uri.Host == "edge.forgecdn.net")
            {
                Require(!request.Headers.Contains("x-api-key"), "An API key must never leave the official API host.");
                var id = int.Parse(path[2]);
                Downloads.Add(id);
                var data = Jars[id].ToArray();
                if (CorruptFile == id) data[^1] ^= 1;
                return new(HttpStatusCode.OK) { Content = new ByteArrayContent(data) };
            }
            Require(uri.Host == "api.curseforge.com" && request.Headers.GetValues("x-api-key").Single() == "fixture-key",
                "The official API request should contain the configured key.");
            if (RejectKey) return new(HttpStatusCode.Forbidden);
            var query = Uri.UnescapeDataString(uri.Query);
            object response;
            if (path is ["v1", "mods", "search"])
            {
                SearchFilters = query.Contains("gameId=432") && query.Contains("classId=6") && query.Contains("gameVersion=1.20.1")
                    && query.Contains("modLoaderType=4") && query.Contains("searchFilter=example mod") && query.Contains("index=20");
                response = new { data = new[] { Project(111) }, pagination = new { totalCount = 42 } };
            }
            else if (path is ["v1", "mods", var projectText, "files"])
            {
                var id = int.Parse(projectText);
                FilesFilters |= query.Contains("gameVersion=1.20.1") && query.Contains("modLoaderType=4");
                RequestedForge |= query.Contains("modLoaderType=1");
                RequestedSecondPage |= query.Contains("index=2&");
                var files = id != 111 ? _files.Values.Where(file => file.ModId == id).ToArray()
                    : query.Contains("index=2&") ? new[] { _files[103], _files[104] } : new[] { _files[101], _files[102] };
                response = new { data = files, pagination = new { totalCount = id == 111 ? 4 : files.Length } };
            }
            else if (path is ["v1", "mods", var projectId]) response = new { data = Project(int.Parse(projectId)) };
            else if (path is ["v1", "fingerprints", "432"])
            {
                using var document = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(ct));
                var ids = document.RootElement.GetProperty("fingerprints").EnumerateArray().Select(item => item.GetInt64()).ToHashSet();
                response = new { data = new { exactMatches = _files.Values.Where(file => ids.Contains(file.FileFingerprint)).Select(file => new { file }) } };
            }
            else throw new InvalidOperationException(uri.AbsolutePath);

            return new(HttpStatusCode.OK) { Content = new StringContent(JsonSerializer.Serialize(response,
                new JsonSerializerOptions(JsonSerializerDefaults.Web))) };
        }

        private static object Project(int id) => new
        {
            id, gameId = 432, classId = 6, name = $"Project {id}", summary = "Fixture", isAvailable = true,
            allowModDistribution = id != 555
        };

        private sealed record Relation(int ModId, int RelationType);
        private sealed record FileHash(string Value, int Algo);
        private sealed record FixtureFile(int Id, int ModId, string DisplayName, string FileName, int ReleaseType,
            string[] GameVersions, Relation[] Dependencies, FileHash[] Hashes, long FileLength, string? DownloadUrl, long FileFingerprint)
        {
            public int GameId => 432;
            public int FileStatus => 4;
            public bool IsAvailable => true;
            public DateTimeOffset FileDate => DateTimeOffset.UnixEpoch;
        }
    }
}
