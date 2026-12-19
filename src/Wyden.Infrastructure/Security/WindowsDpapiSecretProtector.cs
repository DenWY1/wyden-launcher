using System.Security.Cryptography;
using System.Text;
using Wyden.Core.Interfaces;

namespace Wyden.Infrastructure.Security;

public sealed class WindowsDpapiSecretProtector : ISecretProtector
{
    private static readonly byte[] PrimaryEntropy = Encoding.UTF8.GetBytes("Wyden.DPAPI.v1.Entropy");

    // Legacy v0 salt preserved strictly for seamless decryption of tokens saved before the Wyden rebrand
    private static readonly byte[] LegacyV0Entropy =
    [
        0x44, 0x6C, 0x61, 0x75, 0x6E, 0x63, 0x68, 0x65, 0x72, 0x2E,
        0x44, 0x50, 0x41, 0x50, 0x49, 0x2E, 0x76, 0x31, 0x2E,
        0x45, 0x6E, 0x74, 0x72, 0x6F, 0x70, 0x79
    ];

    public string Protect(string plaintext)
    {
        if (string.IsNullOrEmpty(plaintext))
            return string.Empty;

        var data = Encoding.UTF8.GetBytes(plaintext);
        try
        {
            var protectedBytes = ProtectedData.Protect(data, PrimaryEntropy, DataProtectionScope.CurrentUser);
            return Convert.ToBase64String(protectedBytes);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(data);
        }
    }

    public string? Unprotect(string? protectedBase64)
    {
        if (string.IsNullOrWhiteSpace(protectedBase64))
            return null;

        byte[] protectedBytes;
        try
        {
            protectedBytes = Convert.FromBase64String(protectedBase64);
        }
        catch (FormatException)
        {
            return null;
        }

        return TryUnprotectWith(protectedBytes, PrimaryEntropy)
            ?? TryUnprotectWith(protectedBytes, LegacyV0Entropy);
    }

    private static string? TryUnprotectWith(byte[] protectedBytes, byte[] entropy)
    {
        byte[]? plaintextBytes = null;
        try
        {
            plaintextBytes = ProtectedData.Unprotect(protectedBytes, entropy, DataProtectionScope.CurrentUser);
            return Encoding.UTF8.GetString(plaintextBytes);
        }
        catch (CryptographicException)
        {
            return null;
        }
        finally
        {
            if (plaintextBytes is not null)
                CryptographicOperations.ZeroMemory(plaintextBytes);
        }
    }
}
