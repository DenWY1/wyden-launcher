using System.Security.Cryptography;
using System.Text;

namespace Wyden.Infrastructure.Catalog;

internal static partial class CurseForgeBuiltInKey
{
    public static string Value => Decode();

    public static bool HasBuiltInKey => Cipher.Length > 0 && Pad.Length > 0;

    private static string Decode()
    {
        var cipher = Cipher;
        var pad = Pad;
        if (cipher.Length == 0 || pad.Length == 0)
            return string.Empty;

        Span<byte> buffer = cipher.Length <= 256
            ? stackalloc byte[cipher.Length]
            : new byte[cipher.Length];

        try
        {
            for (var i = 0; i < cipher.Length; i++)
            {
                var unrotated = (byte)(((cipher[i] >> 3) | (cipher[i] << 5)) & 0xFF);
                var salt = unchecked((byte)((i * 73 + 0x5A) & 0xFF));
                buffer[i] = (byte)(unrotated ^ pad[i % pad.Length] ^ salt);
            }

            return Encoding.UTF8.GetString(buffer);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(buffer);
        }
    }
}
