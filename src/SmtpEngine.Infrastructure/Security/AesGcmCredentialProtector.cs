using System.Security.Cryptography;
using System.Text;
using SmtpEngine.Domain.Interfaces;

namespace SmtpEngine.Infrastructure.Security;

/// <summary>
/// Encrypts and decrypts SMTP credentials at rest using AES-256-GCM.
/// </summary>
public sealed class AesGcmCredentialProtector : ICredentialProtector
{
    private const string Prefix = "v1:";
    private const int NonceSize = 12;
    private const int TagSize = 16;
    private readonly byte[] _key;

    public AesGcmCredentialProtector(string? base64OrPassphraseKey = null)
    {
        var source = base64OrPassphraseKey
            ?? Environment.GetEnvironmentVariable("SMTP_ENGINE_MASTER_KEY")
            ?? "SmtpEngine-LocalDev-Key-Change-In-Prod!";

        // Derive a deterministic 32-byte AES-256 key using SHA-256 if not already 32 raw bytes
        _key = SHA256.HashData(Encoding.UTF8.GetBytes(source));
    }

    public string Protect(string plainText)
    {
        if (string.IsNullOrEmpty(plainText))
            return string.Empty;

        var plainBytes = Encoding.UTF8.GetBytes(plainText);
        var nonce = RandomNumberGenerator.GetBytes(NonceSize);
        var cipherBytes = new byte[plainBytes.Length];
        var tag = new byte[TagSize];

        using var aes = new AesGcm(_key, TagSize);
        aes.Encrypt(nonce, plainBytes, cipherBytes, tag);

        var combined = new byte[NonceSize + TagSize + cipherBytes.Length];
        Buffer.BlockCopy(nonce, 0, combined, 0, NonceSize);
        Buffer.BlockCopy(tag, 0, combined, NonceSize, TagSize);
        Buffer.BlockCopy(cipherBytes, 0, combined, NonceSize + TagSize, cipherBytes.Length);

        return Prefix + Convert.ToBase64String(combined);
    }

    public string Unprotect(string cipherText)
    {
        if (string.IsNullOrEmpty(cipherText))
            return string.Empty;

        if (!cipherText.StartsWith(Prefix, StringComparison.Ordinal))
            throw new CryptographicException("Invalid encrypted credential format.");

        var combined = Convert.FromBase64String(cipherText[Prefix.Length..]);
        if (combined.Length < NonceSize + TagSize)
            throw new CryptographicException("Corrupted encrypted credential payload.");

        var nonce = combined.AsSpan(0, NonceSize);
        var tag = combined.AsSpan(NonceSize, TagSize);
        var cipherBytes = combined.AsSpan(NonceSize + TagSize);
        var plainBytes = new byte[cipherBytes.Length];

        using var aes = new AesGcm(_key, TagSize);
        aes.Decrypt(nonce, cipherBytes, tag, plainBytes);

        return Encoding.UTF8.GetString(plainBytes);
    }
}
