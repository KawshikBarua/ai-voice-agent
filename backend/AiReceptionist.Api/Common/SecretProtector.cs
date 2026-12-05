using System.Security.Cryptography;
using System.Text;

namespace AiReceptionist.Api.Common;

/// <summary>
/// Encrypts secrets before they are stored in the database (AES-256-GCM). The key is
/// <c>Secrets:EncryptionKey</c> (32 random bytes, base64), kept outside the database. With no key
/// configured, values are stored as before; values saved earlier as plain text still read.
/// </summary>
public static class SecretProtector
{
    public const string ConfigKey = "Secrets:EncryptionKey";
    private const string Prefix = "enc:v1:";
    private const int NonceBytes = 12;
    private const int TagBytes = 16;

    public static string NewKey() => Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));

    /// <summary>Null when none is configured. Throws on a malformed one, rather than silently
    /// storing plain text when the operator believes it is encrypted.</summary>
    public static byte[]? ReadKey(IConfiguration config)
    {
        var text = config[ConfigKey];
        if (string.IsNullOrWhiteSpace(text)) return null;
        var buffer = new byte[64];
        if (!Convert.TryFromBase64String(text.Trim(), buffer, out var length) || length != 32)
            throw new InvalidOperationException($"{ConfigKey} must be 32 random bytes in base64.");
        return buffer[..32];
    }

    public static string? Protect(IConfiguration config, string? value)
    {
        if (string.IsNullOrEmpty(value) || value.StartsWith(Prefix, StringComparison.Ordinal)) return value;
        if (ReadKey(config) is not { } key) return value;

        var plain = Encoding.UTF8.GetBytes(value);
        var sealedBytes = new byte[NonceBytes + TagBytes + plain.Length];
        var nonce = sealedBytes.AsSpan(0, NonceBytes);
        RandomNumberGenerator.Fill(nonce);
        using var aes = new AesGcm(key, TagBytes);
        aes.Encrypt(nonce, plain, sealedBytes.AsSpan(NonceBytes + TagBytes),
            sealedBytes.AsSpan(NonceBytes, TagBytes));
        return Prefix + Convert.ToBase64String(sealedBytes);
    }

    /// <summary>The plain value, or null when it is encrypted and cannot be opened with the
    /// configured key.</summary>
    public static string? Unprotect(IConfiguration config, string? value)
    {
        if (string.IsNullOrEmpty(value) || !value.StartsWith(Prefix, StringComparison.Ordinal)) return value;
        if (ReadKey(config) is not { } key) return null;

        try
        {
            var data = Convert.FromBase64String(value[Prefix.Length..]);
            if (data.Length < NonceBytes + TagBytes) return null;
            var plain = new byte[data.Length - NonceBytes - TagBytes];
            using var aes = new AesGcm(key, TagBytes);
            aes.Decrypt(data.AsSpan(0, NonceBytes), data.AsSpan(NonceBytes + TagBytes),
                data.AsSpan(NonceBytes, TagBytes), plain);
            return Encoding.UTF8.GetString(plain);
        }
        catch (Exception ex) when (ex is FormatException or CryptographicException)
        {
            return null;
        }
    }
}
