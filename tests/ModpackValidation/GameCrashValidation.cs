using MCL.Models;
using MCL.Services;

internal static class GameCrashValidation
{
    private const string Missing = "Mod 'Example Addon' (example_addon) 1.0 requires version 2.4 or later of example_library, which is missing!";
    private const string Conflict = "Mod 'O'Brien UI' (example_ui) 2.0 is incompatible with any version of mod 'Alt UI' (alternate_ui), but a matching version is present: 1.2!";
    private const string ForgeDetails = "Mod ID: 'render_lib', Requested by: 'render_addon', Expected range: '[4.1,5)', Actual version: '3.9'";
    private const string ForgeMissing = "Failure message: Mod §eextra_blocks§r requires §6block_lib§r 1.6 or above\n    Currently, block_lib is not installed";

    internal static void CheckEvidence(string root)
    {
        var runtime = Path.Combine(root, "crash-instance");
        var logs = Directory.CreateDirectory(Path.Combine(runtime, "logs")).FullName;
        var reports = Directory.CreateDirectory(Path.Combine(runtime, "crash-reports")).FullName;
        var latest = Path.Combine(logs, "latest.log");
        var debug = Path.Combine(logs, "debug.log");
        File.WriteAllText(latest, Missing.Replace("example_addon", "old_addon") + "\n");
        File.WriteAllText(debug, Missing.Replace("example_addon", "older_addon") + "\n");
        File.WriteAllText(Path.Combine(reports, "crash-previous.txt"), ForgeMissing.Replace("extra_blocks", "stale_blocks"));
        var session = new GameCrashSession(runtime);
        File.AppendAllText(latest, "[Render thread/INFO]: [CHAT] " + Missing.Replace("example_addon", "chat_addon") + "\n" + Missing + "\n" + ForgeDetails);

        File.WriteAllText(Path.Combine(reports, "crash-this-run.txt"), ForgeMissing + "\n"
            + "Mod ID: 'example_tools' from mod files: example-tools-1.jar, extra-tools-2.jar");
        File.WriteAllText(Path.Combine(reports, "crash-other-run.txt"), ForgeMissing.Replace("extra_blocks", "wrong_run"));
        var output = new ModCrashParser("fixture output");
        output.ReadLine("[ERROR] Crash report saved to: ./crash-reports/crash-this-run.txt");
        output.ReadLine(Conflict);
        output.ReadLine(Missing);
        output.ReadLine("Mod 'Older Addon' (older_api) 1.0 requires version 3.0 or later of mod 'Example Library' (example_library), but only the wrong version is present: 2.4!");
        output.ReadLine("Mod 'Optional Addon' (optional_addon) 1.0 recommends any version of example_library, which is missing!");
        output.ReadLine("Mod 'Client Addon' (client_addon) 1.0 requires any version of client_lib, which is disabled for this environment (client/server only)!");
        output.ReadLine("Mod 'Advisory Addon' (advisory_addon) 1.0 conflicts with any version of client_lib, which is present with the following version: 2.1!");
        output.ReadLine("Mixin apply for mod renderer failed renderer.mixins.json:X from mod renderer -> Example: cannot inject, merged by sample.OtherMixin with priority 999");

        var result = session.Analyze(1, output);
        Require(result.Findings.Count == 9, $"Expected nine findings, got {string.Join(", ", result.Findings.Select(item => item.Title))}");
        Require(result.Findings.Any(finding => finding is
            { Kind: ModCrashKind.Missing, Mod: "example_addon", Related: "example_library", Required: "version 2.4 or later" }),
            "Fabric missing dependency includes its version requirement.");
        Require(result.Findings.Any(finding => finding is
            { Kind: ModCrashKind.Conflict, Mod: "example_ui", Related: "alternate_ui", Actual: "1.2", DisplayName: "O'Brien UI" }),
            "Fabric conflict includes both IDs and the installed version.");
        Require(result.Findings.Any(finding => finding is
            { Kind: ModCrashKind.WrongVersion, Mod: "render_addon", Related: "render_lib", Required: "[4.1,5)", Actual: "3.9" }),
            "Forge version-range mismatch is read from the current log.");
        Require(result.Findings.Any(finding => finding is
            { Kind: ModCrashKind.WrongVersion, Mod: "older_api", Actual: "2.4" }),
            "Fabric reports the installed but incompatible dependency version.");
        Require(result.Findings.Any(finding => finding is
            { Kind: ModCrashKind.Missing, Mod: "extra_blocks", Related: "block_lib", Required: "1.6 or above" }),
            "Forge multiline crash report provides the dependency and minimum version.");
        Require(result.Findings.Any(finding => finding is
            { Kind: ModCrashKind.Duplicate, Mod: "example_tools" } && finding.Actual.Contains("extra-tools-2.jar", StringComparison.Ordinal)),
            "Duplicate mod IDs identify the two reported files.");
        Require(result.Findings.Any(finding => finding is
            { Kind: ModCrashKind.Mixin, Mod: "renderer", Actual: "sample.OtherMixin" }), "Mixin reports the observed failing owner and merged class.");
        Require(result.Sources.Any(source => source.EndsWith("crash-this-run.txt", StringComparison.Ordinal))
            && !result.Sources.Any(source => source.EndsWith("debug.log", StringComparison.Ordinal)),
            "Only the report named by this process and changed logs are read.");
        Require(result.Findings.All(finding => finding.Advice.Length > 0), "Each finding has an actionable recommendation.");

        var clean = new GameCrashSession(runtime).Analyze(23, new ModCrashParser("empty output"));
        Require(clean.Findings.Count == 0 && clean.GeneralProblem is null && clean.Summary.Contains("23", StringComparison.Ordinal),
            "A new run with no changed evidence falls back to its exit code.");
        Console.WriteLine("PASS Crash analysis isolates the current run and explains Fabric/Forge dependencies, conflicts and duplicates.");
    }

    internal static async Task VerifyLaunchAsync(string game, GameVersion version)
    {
        using var service = new GameLaunchService(new LogService(game));
        var failure = new TaskCompletionSource<LaunchProblem>(TaskCreationOptions.RunContinuationsAsynchronously);
        var stopped = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        service.GameFailed += (_, problem) => failure.TrySetResult(problem);
        service.RunningChanged += running => { if (!running) stopped.TrySetResult(); };
        var executable = Path.Combine(AppContext.BaseDirectory, "ModpackValidation.exe");
        var java = new JavaInstallation(executable, 21, "fixture", true);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        await service.LaunchVersionAsync(new LauncherSettings { GameDirectory = game }, version, java,
            new VersionLaunchArguments([], ["--mcl-fixture-crash"]), null, timeout.Token, false);
        var problem = await failure.Task.WaitAsync(timeout.Token);
        await stopped.Task.WaitAsync(timeout.Token);
        Require(problem.CrashAnalysis is { ExitCode: 42 } analysis
            && analysis.Findings.Any(finding => finding.Mod == "example_addon")
            && analysis.Findings.Any(finding => finding.Mod == "extra_blocks"),
            "Real process exit supplies diagnostics from both report and log.");
        Console.WriteLine("PASS Abnormal game process exit automatically returns the analyzed crash.");
    }

    internal static void SimulateGameCrash()
    {
        var logs = Directory.CreateDirectory("logs");
        var reports = Directory.CreateDirectory("crash-reports");
        File.WriteAllText(Path.Combine(logs.FullName, "latest.log"), Missing);
        var report = Path.Combine(reports.FullName, "crash-fixture-client.txt");
        File.WriteAllText(report, ForgeMissing);
        Console.Error.WriteLine($"Crash report saved to: {report}");
        Environment.ExitCode = 42;
    }

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
