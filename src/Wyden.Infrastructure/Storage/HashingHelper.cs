using System.Security.Cryptography;

namespace Wyden.Infrastructure.Storage;

/// <summary>
/// Вычисление криптографических хешей (SHA-1, SHA-512) и CurseForge MurmurHash2
/// (32-bit, seed=1, с обязательным исключением пробельных байтов 9, 10, 13, 32).
/// </summary>
public static class HashingHelper
{
    public static (string Sha512, string Sha1, uint Murmur2, long SizeBytes) ComputeAllFileHashes(string filePath)
    {
        var bytes = File.ReadAllBytes(filePath);
        var sha512 = Convert.ToHexString(SHA512.HashData(bytes)).ToLowerInvariant();
        var sha1 = Convert.ToHexString(SHA1.HashData(bytes)).ToLowerInvariant();
        var murmur2 = ComputeCurseForgeMurmur2(bytes);
        return (sha512, sha1, murmur2, bytes.Length);
    }

    public static string ComputeSha512(string filePath)
    {
        using var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        return Convert.ToHexString(SHA512.HashData(fs)).ToLowerInvariant();
    }

    public static uint ComputeCurseForgeMurmur2(string filePath) =>
        ComputeCurseForgeMurmur2(File.ReadAllBytes(filePath));

    public static uint ComputeCurseForgeMurmur2(ReadOnlySpan<byte> rawBytes)
    {
        // Pass 1: count non-whitespace bytes (skip 9=\t, 10=\n, 13=\r, 32=' ')
        var normalizedLength = 0;
        for (var i = 0; i < rawBytes.Length; i++)
        {
            if (!IsCurseForgeWhitespace(rawBytes[i]))
                normalizedLength++;
        }

        const uint seed = 1u;
        const uint m = 0x5bd1e995u;
        const int r = 24;

        var h = seed ^ (uint)normalizedLength;
        uint chunk = 0;
        var shift = 0;

        for (var i = 0; i < rawBytes.Length; i++)
        {
            var b = rawBytes[i];
            if (IsCurseForgeWhitespace(b))
                continue;

            chunk |= (uint)b << shift;
            shift += 8;

            if (shift == 32)
            {
                var k = chunk;
                k *= m;
                k ^= k >> r;
                k *= m;

                h *= m;
                h ^= k;

                chunk = 0;
                shift = 0;
            }
        }

        if (shift > 0)
        {
            h ^= chunk;
            h *= m;
        }

        h ^= h >> 13;
        h *= m;
        h ^= h >> 15;

        return h;
    }

    private static bool IsCurseForgeWhitespace(byte b) =>
        b is 9 or 10 or 13 or 32;
}
