using System.Text.RegularExpressions;

namespace MCL.Services;

internal enum ModCrashKind { Missing, WrongVersion, Unavailable, Conflict, AdvisoryConflict, Duplicate, Mixin }

internal sealed record ModCrashFinding(ModCrashKind Kind, string Mod, string Related, string Required, string Actual,
    string Source, string DisplayName = "")
{
    private string ModLabel => DisplayName.Length == 0 || DisplayName.Equals(Mod, StringComparison.OrdinalIgnoreCase)
        ? Mod : $"{DisplayName} ({Mod})";

    public string Title => Kind switch
    {
        ModCrashKind.Missing => $"缺少依赖：{ModLabel} → {Related}",
        ModCrashKind.WrongVersion => $"依赖版本不符：{ModLabel} → {Related}",
        ModCrashKind.Unavailable => $"依赖无法加载：{ModLabel} → {Related}",
        ModCrashKind.Conflict => $"模组不兼容：{ModLabel} 与 {Related}",
        ModCrashKind.AdvisoryConflict => $"可能冲突：{ModLabel} 与 {Related}",
        ModCrashKind.Duplicate => $"重复的模组 ID：{ModLabel}",
        _ => $"Mixin 应用失败：{ModLabel}"
    };

    public string Detail => Kind switch
    {
        ModCrashKind.Duplicate => $"加载器报告了多个文件：{Actual}",
        ModCrashKind.Mixin => Actual.Length == 0 ? "日志指出这个模组的注入未成功。"
            : $"日志还指出目标已被 {Actual} 修改，可能存在注入冲突。",
        ModCrashKind.Conflict or ModCrashKind.AdvisoryConflict => $"冲突版本范围：{Required}。检测到：{Actual}。",
        _ => $"所需版本：{Required}。当前状态：{(Kind == ModCrashKind.Missing ? "未检测到" : Actual)}。"
    };

    public string Advice => Kind switch
    {
        ModCrashKind.Missing or ModCrashKind.WrongVersion when Related == "minecraft" =>
            $"使用满足 {Required} 的 Minecraft 版本，或更换为适用于当前 Minecraft 版本的 {Mod}。",
        ModCrashKind.Missing or ModCrashKind.WrongVersion when Related is "forge" or "fabricloader" or "neoforge" or "quilt_loader" =>
            $"检查实例的加载器类型与版本，使用符合 {Required} 的 {Related}，或更换 {Mod} 的兼容版本。",
        ModCrashKind.Missing or ModCrashKind.WrongVersion when Related == "java" =>
            $"在独立版本设置中选择符合 {Required} 的 Java，或更换 {Mod} 的兼容版本。",
        ModCrashKind.Missing => $"安装符合版本要求、且适配当前 Minecraft 和加载器的 {Related}，或暂时停用 {Mod}。",
        ModCrashKind.WrongVersion => $"把 {Related} 替换为符合要求的版本，并确认其他依赖它的模组也支持该版本。",
        ModCrashKind.Unavailable => $"检查 {Related} 是否支持客户端，并先解决列表中与它有关的依赖问题。",
        ModCrashKind.Conflict or ModCrashKind.AdvisoryConflict =>
            "检查两个模组是否有可共存的版本；否则在备份后暂时停用其中一个，再重新启动验证。",
        ModCrashKind.Duplicate => $"检查列出的 JAR，只保留一份提供 {Mod} 的兼容文件。整合包内嵌的副本应通过更换外层模组版本处理。",
        _ => $"核对 {Mod} 对当前 Minecraft、加载器和依赖版本的支持。备份后可暂时停用近期添加的相关模组，逐项验证。"
    };
}

internal sealed class ModCrashParser(string source)
{
    private const string Id = @"[a-z0-9][a-z0-9_.-]{0,79}";
    private static readonly Regex ForgeEntry = Rule(
        $@"\bMod ID:\s*'(?<dep>{Id})',\s*Requested by:\s*'(?<mod>{Id})',\s*Expected range:\s*'(?<range>[^'\r\n]{{1,160}})',\s*Actual version:\s*'(?<actual>[^'\r\n]{{1,160}})'");
    private static readonly Regex ForgeRequirement = Rule(
        $@"\bMod\s+(?<mod>{Id})\s+(?:requires|only supports)\s+(?<dep>{Id})\s+(?<range>[^<\r\n]{{1,160}})$");
    private static readonly Regex ForgeCurrent = Rule(
        $@"\bCurrently,\s*(?<dep>{Id})\s+is\s+(?:(?<missing>not installed)|(?:version\s+)?(?<actual>[a-z0-9][a-z0-9_.+\-]{{0,79}}))\s*[.!]?$");
    private static readonly Regex ForgeDuplicate = Rule(
        $@"\bMod ID:\s*'(?<mod>{Id})'\s+from mod files:\s*(?<files>.{{1,240}})$");
    private const string FabricDependency = @"(?:(?:mod\s+)?'[^\r\n]{1,120}?'\s+\((?<dep>" + Id + @")\)|'?(?<dep>" + Id + @")'?)";
    private static readonly Regex FabricIssue = Rule(
        $@"\bMod\s+'(?<name>[^\r\n]{{1,120}}?)'\s+\((?<mod>{Id})\)\s+\S+\s+(?<verb>requires|is incompatible with|conflicts with)\s+(?<range>.{{1,160}}?)\s+of\s+{FabricDependency},\s*(?<status>.{{1,300}})$");
    private static readonly Regex MixinFailure = Rule($@"\bMixin apply for mod\s+(?<mod>{Id})\s+failed\b");
    private static readonly Regex MixinOwner = Rule(@"\bmerged by\s+(?<owner>[a-z0-9_.$]{1,160})\s+with priority\b");
    private static readonly Regex CrashSaved = Rule(@"\bcrash report (?:has been )?saved to:.*?(?<name>crash-[^<>:/\\\r\n]{1,110}\.txt)\b");
    private static readonly Regex TextFormatting = Rule(@"\x1b\[[0-9;]*m|§[0-9a-fk-or]");

    internal const int FindingLimit = 30;
    internal string Source => source;
    private readonly List<ModCrashFinding> _findings = [];
    private readonly HashSet<ModCrashFinding> _seen = [];
    private (string Mod, string Dependency, string Range)? _pendingForge;
    private int _forgeLines;
    internal IReadOnlyList<ModCrashFinding> Findings => _findings;
    internal LaunchProblem? GeneralProblem { get; private set; }
    internal string? ReportedCrashFile { get; private set; }

    internal void ClearContext() => _pendingForge = null;

    internal void ReadLine(string line)
    {
        if (line.Length > 8192) line = line[..8192];
        if (line.Contains("[CHAT]", StringComparison.OrdinalIgnoreCase)) return;
        var xmlEnd = line.IndexOf("]]></log4j:Message>", StringComparison.Ordinal);
        if (xmlEnd >= 0) line = line[..xmlEnd];
        if (line.Contains('§') || line.Contains('\u001b')) line = TextFormatting.Replace(line, "");
        GeneralProblem ??= LaunchTroubleshooter.FromOutput(line);
        if (line.Contains("crash report", StringComparison.OrdinalIgnoreCase) && CrashSaved.Match(line) is { Success: true } saved)
            ReportedCrashFile = Value(saved, "name");
        if (_findings.Count >= FindingLimit) return;

        if (_pendingForge is { } pending)
        {
            var current = ForgeCurrent.Match(line);
            if (current.Success && Value(current, "dep").Equals(pending.Dependency, StringComparison.OrdinalIgnoreCase))
            {
                var missing = current.Groups["missing"].Success;
                Add(missing ? ModCrashKind.Missing : ModCrashKind.WrongVersion,
                    pending.Mod, pending.Dependency, pending.Range, Value(current, "actual"));
                _pendingForge = null;
                return;
            }
            if (--_forgeLines == 0) _pendingForge = null;
        }

        if (line.Contains("Mod ID:", StringComparison.OrdinalIgnoreCase))
        {
            var entry = ForgeEntry.Match(line);
            if (entry.Success)
            {
                var actual = Value(entry, "actual");
                var missing = actual.Equals("[MISSING]", StringComparison.OrdinalIgnoreCase);
                Add(missing ? ModCrashKind.Missing : ModCrashKind.WrongVersion,
                    Value(entry, "mod"), Value(entry, "dep"), Value(entry, "range"), missing ? "" : actual);
                return;
            }
            var duplicate = ForgeDuplicate.Match(line);
            if (duplicate.Success) Add(ModCrashKind.Duplicate, Value(duplicate, "mod"), "", "", Value(duplicate, "files"));
            return;
        }

        if (line.Contains("Mod '", StringComparison.OrdinalIgnoreCase))
        {
            var fabric = FabricIssue.Match(line);
            if (fabric.Success) ReadFabric(fabric);
            return;
        }

        if (line.Contains(" requires ", StringComparison.OrdinalIgnoreCase)
            || line.Contains(" only supports ", StringComparison.OrdinalIgnoreCase))
        {
            var requirement = ForgeRequirement.Match(line);
            if (requirement.Success)
            {
                _pendingForge = (Value(requirement, "mod"), Value(requirement, "dep"), Value(requirement, "range"));
                _forgeLines = 4;
            }
        }

        if (line.Contains("Mixin apply for mod", StringComparison.OrdinalIgnoreCase))
        {
            var mixin = MixinFailure.Match(line);
            if (mixin.Success)
                Add(ModCrashKind.Mixin, Value(mixin, "mod"), "", "", Value(MixinOwner.Match(line), "owner"));
        }
    }

    private void ReadFabric(Match issue)
    {
        var status = Value(issue, "status");
        var verb = Value(issue, "verb");
        var kind = verb.ToLowerInvariant() switch
        {
            "is incompatible with" when status.Contains("matching version", StringComparison.OrdinalIgnoreCase) => ModCrashKind.Conflict,
            "conflicts with" when status.Contains("present", StringComparison.OrdinalIgnoreCase) => ModCrashKind.AdvisoryConflict,
            "requires" when status.StartsWith("which is missing", StringComparison.OrdinalIgnoreCase) => ModCrashKind.Missing,
            "requires" when status.StartsWith("but only the wrong version", StringComparison.OrdinalIgnoreCase) => ModCrashKind.WrongVersion,
            "requires" when status.StartsWith("which is disabled", StringComparison.OrdinalIgnoreCase)
                || status.StartsWith("which can't be loaded", StringComparison.OrdinalIgnoreCase) => ModCrashKind.Unavailable,
            _ => (ModCrashKind?)null
        };
        if (kind is not { } recognized) return;
        var separator = status.IndexOf(':');
        var actual = separator >= 0 ? status[(separator + 1)..].Trim().TrimEnd('!', '.') : "";
        if (recognized == ModCrashKind.Unavailable)
            actual = status.StartsWith("which is disabled", StringComparison.OrdinalIgnoreCase)
                ? "不适用于当前客户端或服务端环境" : "受加载器的其他约束限制";
        Add(recognized, Value(issue, "mod"), Value(issue, "dep"), Value(issue, "range"), actual, Value(issue, "name"));
    }

    private void Add(ModCrashKind kind, string mod, string related, string required, string actual, string displayName = "")
    {
        var finding = new ModCrashFinding(kind, mod.ToLowerInvariant(), related.ToLowerInvariant(),
            required == "any" ? "任意版本" : required, actual, source, displayName);
        if (_seen.Add(finding)) _findings.Add(finding);
    }

    private static string Value(Match match, string name) =>
        new(match.Groups[name].Value.Trim().Where(character => !char.IsControl(character)).ToArray());

    private static Regex Rule(string pattern) =>
        new(pattern, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);
}
