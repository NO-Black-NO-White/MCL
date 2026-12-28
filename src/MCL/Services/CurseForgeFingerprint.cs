using System.Security.Cryptography;

namespace MCL.Services;

internal static class CurseForgeFingerprint
{
    // CurseForge uses MurmurHash2 with seed 1 after removing these four ASCII whitespace bytes.
    private static bool Ignore(byte value) => value is 9 or 10 or 13 or 32;

    internal static async Task<(string Sha512, string Sha1, uint Fingerprint)> ReadAsync(Stream input, CancellationToken ct)
    {
        using var sha512 = IncrementalHash.CreateHash(HashAlgorithmName.SHA512);
        using var sha1 = IncrementalHash.CreateHash(HashAlgorithmName.SHA1);
        var buffer = new byte[65536];
        uint length = 0;
        int count;
        while ((count = await input.ReadAsync(buffer, ct).ConfigureAwait(false)) > 0)
        {
            sha512.AppendData(buffer, 0, count);
            sha1.AppendData(buffer, 0, count);
            for (var index = 0; index < count; index++)
                if (!Ignore(buffer[index])) length++;
        }

        input.Position = 0;
        const uint multiply = 0x5bd1e995;
        uint hash = 1 ^ length;
        uint word = 0;
        var shift = 0;
        while ((count = await input.ReadAsync(buffer, ct).ConfigureAwait(false)) > 0)
        {
            for (var index = 0; index < count; index++)
            {
                var value = buffer[index];
                if (Ignore(value)) continue;
                word |= (uint)value << shift;
                shift += 8;
                if (shift != 32) continue;
                word = unchecked(word * multiply);
                word ^= word >> 24;
                hash = unchecked((hash * multiply) ^ (word * multiply));
                word = 0;
                shift = 0;
            }
        }
        if (shift != 0) hash = unchecked((hash ^ word) * multiply);
        hash = unchecked((hash ^ (hash >> 13)) * multiply);
        hash ^= hash >> 15;
        return (Convert.ToHexString(sha512.GetHashAndReset()).ToLowerInvariant(),
            Convert.ToHexString(sha1.GetHashAndReset()).ToLowerInvariant(), hash);
    }
}
