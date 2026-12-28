using System.Globalization;
using System.Text;

namespace MCL.Models;

internal enum VersionJavaMode { Inherit, Automatic, Custom }

internal sealed record VersionLaunchProfile(int? MemoryMb = null, VersionJavaMode JavaMode = VersionJavaMode.Inherit,
    string JavaPath = "", string JvmArguments = "", string GameArguments = "")
{
    internal static readonly VersionLaunchProfile Inherited = new();
    internal const int MinMemoryMb = 512;
    internal const int MaxMemoryMb = 65536;
    internal const int MaxArgumentLength = 4096;

    internal static int? ParseMemory(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        if (int.TryParse(text.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var value)
            && value is >= MinMemoryMb and <= MaxMemoryMb) return value;
        throw new InvalidDataException($"最大内存请输入 {MinMemoryMb}–{MaxMemoryMb} MB 的整数，或留空使用全局内存。");
    }

    internal int EffectiveMemory(int globalMemory) => MemoryMb is >= MinMemoryMb and <= MaxMemoryMb ? MemoryMb.Value : globalMemory;

    internal VersionLaunchArguments ParseArguments()
    {
        var jvm = Split(JvmArguments, "JVM 参数");
        foreach (var item in jvm)
        {
            var key = item.Split('=', 2)[0];
            if (key.Length < 2 || key[0] != '-' || key is "--" or "-cp" or "-classpath" or "--class-path" or "-jar" or "-m" or "--module"
                || key.StartsWith("-Xmx", StringComparison.Ordinal) || key.StartsWith("-Xms", StringComparison.Ordinal)
                || key is "-XX:MaxHeapSize" or "-XX:InitialHeapSize" or "-Djava.class.path" or "-Djava.library.path")
                throw new InvalidDataException("JVM 参数请填写独立选项，例如 -Dkey=value。内存、类路径和启动入口由 MCL 配置。");
        }
        var game = Split(GameArguments, "游戏参数");
        return new VersionLaunchArguments(jvm, game);
    }

    private static IReadOnlyList<string> Split(string text, string label)
    {
        if (text.Length > MaxArgumentLength || text.Contains('\0'))
            throw new InvalidDataException($"{label}无效或超过 {MaxArgumentLength} 个字符。");

        var result = new List<string>();
        var argument = new StringBuilder();
        var quoted = false;
        var started = false;
        var backslashes = 0;
        foreach (var character in text)
        {
            if (character == '\\')
            {
                backslashes++;
                continue;
            }
            if (character == '"')
            {
                argument.Append('\\', backslashes / 2);
                if (backslashes % 2 == 0) quoted = !quoted;
                else argument.Append('"');
                backslashes = 0;
                started = true;
                continue;
            }
            argument.Append('\\', backslashes);
            started |= backslashes != 0;
            backslashes = 0;
            if (!quoted && char.IsWhiteSpace(character))
            {
                if (started) result.Add(argument.ToString());
                argument.Clear();
                started = false;
            }
            else
            {
                argument.Append(character);
                started = true;
            }
        }
        if (quoted) throw new InvalidDataException($"{label}中的双引号未闭合。");
        argument.Append('\\', backslashes);
        if (started || backslashes != 0) result.Add(argument.ToString());
        return result;
    }

    internal static bool FitsJava(JavaInstallation java, int requiredMajor, int memoryMb) =>
        java.MajorVersion >= requiredMajor && (java.Is64Bit || memoryMb <= 1536);
}

internal sealed record VersionLaunchArguments(IReadOnlyList<string> Jvm, IReadOnlyList<string> Game)
{
    internal static readonly VersionLaunchArguments Empty = new([], []);
}
