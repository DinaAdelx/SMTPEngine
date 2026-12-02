using System.Security.Cryptography;
using System.Text;
using SmtpEngine.Domain.Interfaces;

namespace SmtpEngine.Infrastructure.Security;

/// <summary>
/// Encrypts and decrypts SMTP credentials at rest using AES-256-GCM with key versioning.
/// Fails closed if no master key is configured.
/// </summary>
public sealed class AesGcmCredentialProtector : ICredentialProtector
{
    private const string CurrentVersion = "v2";
    private const int NonceSize = 12;
    private const int TagSize = 16;
    private readonly string _activeKeyId;
    private readonly Dictionary<string, byte[]> _keys = new(StringComparer.Ordinal);

    public AesGcmCredentialProtector(
        string? masterKey = null,
        string activeKeyId = "default",
        IReadOnlyDictionary<string, string>? additionalKeys = null)
    {
        var source = masterKey ?? Environment.GetEnvironmentVariable("SMTP_ENGINE_MASTER_KEY");
        if (string.IsNullOrWhiteSpace(source))
        {
            throw new InvalidOperationException(
                "SMTP_ENGINE_MASTER_KEY (or Encryption:MasterKey) is not configured. " +
                "Refusing to initialize credential protection without an explicit encryption key.");
        }

        _activeKeyId = string.IsNullOrWhiteSpace(activeKeyId) ? "default" : activeKeyId;
        _keys[_activeKeyId] = DeriveKey(source);

        if (additionalKeys != null)
        {
            foreach (var (id, secret) in additionalKeys)
            {
                if (!string.IsNullOrWhiteSpace(id) && !string.IsNullOrWhiteSpace(secret))
                    _keys[id] = DeriveKey(secret);
            }
        }
    }

    public string Protect(string plainText)
    {
        if (string.IsNullOrEmpty(plainText))
            return string.Empty;

        var key = _keys[_activeKeyId];
        var plainBytes = Encoding.UTF8.GetBytes(plainText);
        var nonce = RandomNumberGenerator.GetBytes(NonceSize);
        var cipherBytes = new byte[plainBytes.Length];
        var tag = new byte[TagSize];

        using var aes = new AesGcm(key, TagSize);
        aes.Encrypt(nonce, plainBytes, cipherBytes, tag);

        var combined = new byte[NonceSize + TagSize + cipherBytes.Length];
        Buffer.BlockCopy(nonce, 0, combined, 0, NonceSize);
        Buffer.BlockCopy(tag, 0, combined, NonceSize, TagSize);
        Buffer.BlockCopy(cipherBytes, 0, combined, NonceSize + TagSize, cipherBytes.Length);

        return $"{CurrentVersion}:{_activeKeyId}:{Convert.ToBase64String(combined)}";
    }

    public string Unprotect(string cipherText)
    {
        if (string.IsNullOrEmpty(cipherText))
            return string.Empty;

        byte[] key;
        string base64Payload;

        if (cipherText.StartsWith("v2:", StringComparison.Ordinal))
        {
            var rest = cipherText[3..];
            var sep = rest.IndexOf(':');
            if (sep <= 0)
                throw new CryptographicException("Invalid v2 encrypted credential format.");

            var keyId = rest[..sep];
            base64Payload = rest[(sep + 1)..];
            if (!_keys.TryGetValue(keyId, out key!))
                throw new CryptographicException($"Encryption key '{keyId}' is not available for decryption.");
        }
        else if (cipherText.StartsWith("v1:", StringComparison.Ordinal))
        {
            key = _keys[_activeKeyId];
            base64Payload = cipherText[3..];
        }
        else
        {
            throw new CryptographicException("Invalid encrypted credential format.");
        }

        var combined = Convert.FromBase64String(base64Payload);
        if (combined.Length < NonceSize + TagSize)
            throw new CryptographicException("Corrupted encrypted credential payload.");

        var nonce = combined.AsSpan(0, NonceSize);
        var tag = combined.AsSpan(NonceSize, TagSize);
        var cipherBytes = combined.AsSpan(NonceSize + TagSize);
        var plainBytes = new byte[cipherBytes.Length];

        using var aes = new AesGcm(key, TagSize);
        aes.Decrypt(nonce, cipherBytes, tag, plainBytes);

        return Encoding.UTF8.GetString(plainBytes);
    }

    private static byte[] DeriveKey(string source) =>
        SHA256.HashData(Encoding.UTF8.GetBytes(source));
}
