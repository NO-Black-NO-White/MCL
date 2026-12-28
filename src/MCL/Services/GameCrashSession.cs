namespace MCL.Services;

internal sealed record GameCrashAnalysis(int ExitCode, IReadOnlyList<ModCrashFinding> Findings,
    IReadOnlyList<string> Sources, LaunchProblem? GeneralProblem)
{
    internal string Summary => Findings.Count switch
    {
        0 => GeneralProblem?.Message ?? $"游戏异常退出（代码 {ExitCode}）。本次日志无法确认具体原因。",
        1 => Findings[0].Title,
        _ => $"发现 {Findings.Count} 条模组相关线索。{Findings[0].Title}。"
    };
}

internal sealed class GameCrashSession
{
    private const int WindowBytes = 512 * 1024;
    private const int FingerprintBytes = 256;
    private static readonly string[] LogFiles = ["latest.log", "debug.log"];
    private readonly string _directory;
    private readonly Dictionary<string, FileStamp> _before = new(StringComparer.OrdinalIgnoreCase);
    private readonly DateTime _startedUtc;

    internal GameCrashSession(string directory)
    {
        _directory = directory;
        foreach (var path in Logs().Concat(Reports()))
        {
            if (Stamp(path, IsLog(path)) is { } stamp) _before[path] = stamp;
        }
        _startedUtc = DateTime.UtcNow;
    }

    internal GameCrashAnalysis Analyze(int exitCode, params ModCrashParser[] processOutput)
    {
        var parsers = new List<ModCrashParser>();
        var reportedName = processOutput.Select(parser => parser.ReportedCrashFile).FirstOrDefault(name => name is not null);
        var report = Reports()
            .Select(path => (Path: path, Stamp: Stamp(path)))
            .Where(item => item.Stamp is { } stamp && IsFromRun(item.Path, stamp))
            .OrderByDescending(item => Path.GetFileName(item.Path).Equals(reportedName, StringComparison.OrdinalIgnoreCase))
            .ThenByDescending(item => item.Stamp!.WrittenUtc)
            .Select(item => item.Path).FirstOrDefault();

        foreach (var path in Logs().Concat(report is null ? [] : new[] { report }))
        {
            if (ReadFile(path) is { } parser) parsers.Add(parser);
        }

        var sources = parsers.Select(parser => parser.Source).Concat(processOutput.Select(parser => parser.Source)).ToArray();
        // The logs contain Forge's exact ranges. Prefer those over repeated human-readable versions.
        var findings = parsers.Concat(processOutput).SelectMany(parser => parser.Findings)
            .GroupBy(finding => (finding.Kind, finding.Mod, finding.Related))
            .Select(group => group.OrderByDescending(finding => finding.Actual.Length != 0).First())
            .OrderBy(finding => finding.Kind)
            .Take(ModCrashParser.FindingLimit).ToArray();
        var generalProblem = processOutput.Concat(parsers).Select(parser => parser.GeneralProblem).FirstOrDefault(item => item is not null);
        return new GameCrashAnalysis(exitCode, findings, sources, generalProblem);
    }

    private bool IsFromRun(string path, FileStamp stamp)
    {
        if (stamp.WrittenUtc < _startedUtc.AddSeconds(-2)) return false;
        return !_before.TryGetValue(path, out var before)
            || before.WrittenUtc != stamp.WrittenUtc || before.Length != stamp.Length || before.CreatedUtc != stamp.CreatedUtc
            || !before.Tail.AsSpan().SequenceEqual(stamp.Tail);
    }

    private ModCrashParser? ReadFile(string path)
    {
        if (Stamp(path, IsLog(path)) is not { } stamp || !IsFromRun(path, stamp)) return null;
        try
        {
            using var input = OpenFile(path);
            var start = 0L;
            if (_before.TryGetValue(path, out var before) && before.CreatedUtc == stamp.CreatedUtc
                && before.Tail.Length > 0 && input.Length > before.Length)
            {
                input.Position = before.Length - before.Tail.Length;
                var probe = new byte[before.Tail.Length];
                if (input.ReadAtLeast(probe, probe.Length, throwOnEndOfStream: false) == probe.Length
                    && probe.AsSpan().SequenceEqual(before.Tail))
                    start = before.Length;
            }

            var parser = new ModCrashParser(Path.GetRelativePath(_directory, path));
            var length = input.Length;
            var discardFirst = start > 0 && _before[path].Tail[^1] != (byte)'\n';
            var available = length - start;
            if (available <= 2 * WindowBytes)
                ReadWindow(input, start, (int)available, discardFirst, parser);
            else
            {
                ReadWindow(input, start, WindowBytes, discardFirst, parser);
                parser.ClearContext();
                ReadWindow(input, length - WindowBytes, WindowBytes, true, parser);
            }
            return parser;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
    }

    private static void ReadWindow(FileStream input, long start, int count, bool discardFirst, ModCrashParser parser)
    {
        if (count <= 0) return;
        input.Position = start;
        var bytes = new byte[count];
        var read = input.ReadAtLeast(bytes, count, throwOnEndOfStream: false);
        using var content = new MemoryStream(bytes, 0, read);
        using var reader = new StreamReader(content);
        if (discardFirst) reader.ReadLine();
        while (reader.ReadLine() is { } line) parser.ReadLine(line);
    }

    private IEnumerable<string> Logs()
    {
        var logs = Path.Combine(_directory, "logs");
        if (IsRegularDirectory(logs))
            foreach (var name in LogFiles) yield return Path.Combine(logs, name);
    }

    private static bool IsLog(string path) => LogFiles.Contains(Path.GetFileName(path), StringComparer.OrdinalIgnoreCase);

    private string[] Reports()
    {
        var reports = Path.Combine(_directory, "crash-reports");
        if (!IsRegularDirectory(reports)) return [];
        try
        {
            return Directory.GetFiles(reports, "crash-*.txt", new EnumerationOptions
            {
                AttributesToSkip = FileAttributes.ReparsePoint | FileAttributes.Directory,
                IgnoreInaccessible = true,
                MatchCasing = MatchCasing.CaseInsensitive
            });
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return []; }
    }

    private static bool IsRegularDirectory(string path)
    {
        try
        {
            return (File.GetAttributes(path) & (FileAttributes.Directory | FileAttributes.ReparsePoint)) == FileAttributes.Directory;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }
    }

    private static FileStream OpenFile(string path) => new(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);

    private static FileStamp? Stamp(string path, bool fingerprint = false)
    {
        try
        {
            var file = new FileInfo(path);
            if (!file.Exists || (file.Attributes & (FileAttributes.ReparsePoint | FileAttributes.Directory)) != 0) return null;
            var length = file.Length;
            var created = file.CreationTimeUtc;
            var written = file.LastWriteTimeUtc;
            return new FileStamp(created, written, length, fingerprint ? ReadFingerprint(path) : []);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
    }

    private static byte[] ReadFingerprint(string path)
    {
        try
        {
            using var input = OpenFile(path);
            var tail = new byte[(int)Math.Min(input.Length, FingerprintBytes)];
            input.Seek(-tail.Length, SeekOrigin.End);
            input.ReadExactly(tail);
            return tail;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return []; }
    }

    private sealed record FileStamp(DateTime CreatedUtc, DateTime WrittenUtc, long Length, byte[] Tail);
}
