using System.Security.Cryptography;
using System.Text;

namespace AiReceptionist.SuperAdmin.Security;

/// <summary>Time-based one-time codes (RFC 6238, SHA-1, 6 digits, 30 seconds), as read by Google
/// Authenticator, Microsoft Authenticator and similar apps.</summary>
public static class Totp
{
    private const string Alphabet = "ABCDEFGHIJKLMNOPQRSTUVWXYZ234567";
    private const int StepSeconds = 30;

    public static string NewSecret()
    {
        // 32 characters of 5 bits each = 160 bits.
        var chars = new char[32];
        for (var i = 0; i < chars.Length; i++)
            chars[i] = Alphabet[RandomNumberGenerator.GetInt32(Alphabet.Length)];
        return new string(chars);
    }

    public static byte[] DecodeBase32(string text)
    {
        var output = new List<byte>();
        int buffer = 0, bits = 0;
        foreach (var c in text.ToUpperInvariant())
        {
            if (c is ' ' or '=' or '-') continue;
            var value = Alphabet.IndexOf(c);
            if (value < 0) throw new FormatException("Not a base32 secret.");
            buffer = (buffer << 5) | value;
            bits += 5;
            if (bits < 8) continue;
            bits -= 8;
            output.Add((byte)(buffer >> bits));
            buffer &= (1 << bits) - 1;
        }
        return output.ToArray();
    }

    public static string Code(byte[] key, long step)
    {
        var counter = BitConverter.GetBytes(step);
        if (BitConverter.IsLittleEndian) Array.Reverse(counter);
        var hash = HMACSHA1.HashData(key, counter);
        var offset = hash[^1] & 0x0F;
        var binary = ((hash[offset] & 0x7F) << 24) | (hash[offset + 1] << 16)
                     | (hash[offset + 2] << 8) | hash[offset + 3];
        return (binary % 1_000_000).ToString("D6");
    }

    /// <summary>The time step the code belongs to (one step of clock drift allowed), or null.</summary>
    public static long? Match(byte[] key, string? code, DateTimeOffset now)
    {
        var presented = Encoding.ASCII.GetBytes((code ?? "").Replace(" ", ""));
        var current = now.ToUnixTimeSeconds() / StepSeconds;
        for (var step = current - 1; step <= current + 1; step++)
            if (CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(Code(key, step)), presented))
                return step;
        return null;
    }
}
