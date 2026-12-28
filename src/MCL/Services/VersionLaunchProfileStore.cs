using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using MCL.Models;

namespace MCL.Services;

internal sealed class VersionLaunchProfileStore(string dataDirectory)
{
    internal VersionLaunchProfile Load(GameVersion version)
    {
        try
        {
            using var stream = File.OpenRead(ProfilePath(version));
            if (stream.Length <= 65536 && JsonSerializer.Deserialize<VersionLaunchProfile>(stream) is { } profile)
                return profile with
                {
                    JavaMode = Enum.IsDefined(profile.JavaMode) ? profile.JavaMode : VersionJavaMode.Inherit,
                    JavaPath = profile.JavaPath ?? "",
                    JvmArguments = profile.JvmArguments ?? "",
                    GameArguments = profile.GameArguments ?? ""
                };
            throw new InvalidDataException("版本设置文件为空或过大。");
        }
        catch (FileNotFoundException) { return VersionLaunchProfile.Inherited; }
        catch (DirectoryNotFoundException) { return VersionLaunchProfile.Inherited; }
    }

    internal void Save(GameVersion version, VersionLaunchProfile profile)
    {
        var path = ProfilePath(version);
        if (profile == VersionLaunchProfile.Inherited)
        {
            if (Directory.Exists(Path.GetDirectoryName(path))) File.Delete(path);
            return;
        }

        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var temporaryPath = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var stream = new FileStream(temporaryPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                JsonSerializer.Serialize(stream, profile);
                stream.Flush(flushToDisk: true);
            }
            File.Move(temporaryPath, path, overwrite: true);
        }
        finally { File.Delete(temporaryPath); }
    }

    private string ProfilePath(GameVersion version)
    {
        var directory = Path.TrimEndingDirectorySeparator(Path.GetFullPath(version.VersionDirectory)).ToUpperInvariant();
        var key = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(directory)));
        return Path.Combine(dataDirectory, "version-launch", key + ".json");
    }
}
