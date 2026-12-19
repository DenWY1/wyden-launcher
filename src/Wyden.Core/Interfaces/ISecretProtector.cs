namespace Wyden.Core.Interfaces;

public interface ISecretProtector
{
    string Protect(string plaintext);
    string? Unprotect(string? protectedBase64);
}
