using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;

namespace Moda.Identity;

internal static class MfaPurposes
{
    public const string Enrollment = "Enrollment";
    public const string Login = "Login";
    public const string Change = "Change";
    public const string SecretProtector = "MODA.Identity.MfaSecret.v1";
    public const int MaxAttempts = 5;
    public const int RecoveryCodeCount = 10;
}

internal static class MfaAuthenticator
{
    private const string Base32Alphabet = "ABCDEFGHIJKLMNOPQRSTUVWXYZ234567";
    private const long TimestepSeconds = 30;
    private const int CodeDigits = 6;

    public static string CreateSecret() => EncodeBase32(RandomNumberGenerator.GetBytes(20));

    public static string CreateRecoveryCode()
    {
        var body = EncodeBase32(RandomNumberGenerator.GetBytes(10));
        return string.Join('-', Enumerable.Range(0, body.Length / 4).Select(index => body.Substring(index * 4, 4)));
    }

    public static string HashRecoveryCode(string userId, string code)
    {
        var normalized = NormalizeRecoveryCode(code);
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(userId + ":" + normalized)));
    }

    public static bool HasRecoveryCodeShape(string? code) =>
        !string.IsNullOrWhiteSpace(code) && NormalizeRecoveryCode(code).Length is >= 16 and <= 32 &&
        NormalizeRecoveryCode(code).All(character => Base32Alphabet.IndexOf(character) >= 0);

    public static bool TryVerify(string secret, string? code, DateTimeOffset now, out long matchedStep)
    {
        matchedStep = -1;
        if (code is null || code.Length != CodeDigits || code.Any(character => character is < '0' or > '9')) return false;

        var key = DecodeBase32(secret);
        var currentStep = now.ToUnixTimeSeconds() / TimestepSeconds;
        var matches = false;
        for (var step = Math.Max(0, currentStep - 1); step <= currentStep + 1; step++)
        {
            var expected = ComputeCode(key, step);
            if (CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(expected), Encoding.ASCII.GetBytes(code)))
            {
                matches = true;
                matchedStep = step;
            }
        }
        return matches;
    }

    public static string BuildOtpAuthUri(string secret, string accountName)
    {
        const string issuer = "MODA";
        var label = Uri.EscapeDataString(issuer + ":" + accountName);
        return $"otpauth://totp/{label}?secret={Uri.EscapeDataString(secret)}&issuer={Uri.EscapeDataString(issuer)}&algorithm=SHA1&digits={CodeDigits}&period={TimestepSeconds}";
    }

    private static string NormalizeRecoveryCode(string code) =>
        new(code.Where(character => !char.IsWhiteSpace(character) && character != '-').Select(char.ToUpperInvariant).ToArray());

    private static string ComputeCode(byte[] key, long step)
    {
        Span<byte> message = stackalloc byte[sizeof(long)];
        BinaryPrimitives.WriteInt64BigEndian(message, step);
        using var hmac = new HMACSHA1(key);
        var digest = hmac.ComputeHash(message.ToArray());
        var offset = digest[^1] & 0x0f;
        var binary = ((digest[offset] & 0x7f) << 24) |
            ((digest[offset + 1] & 0xff) << 16) |
            ((digest[offset + 2] & 0xff) << 8) |
            (digest[offset + 3] & 0xff);
        return (binary % 1_000_000).ToString("D6", System.Globalization.CultureInfo.InvariantCulture);
    }

    private static string EncodeBase32(ReadOnlySpan<byte> bytes)
    {
        var output = new StringBuilder((bytes.Length * 8 + 4) / 5);
        var buffer = 0;
        var bits = 0;
        foreach (var value in bytes)
        {
            buffer = (buffer << 8) | value;
            bits += 8;
            while (bits >= 5)
            {
                bits -= 5;
                output.Append(Base32Alphabet[(buffer >> bits) & 0x1f]);
                buffer &= (1 << bits) - 1;
            }
        }
        if (bits > 0) output.Append(Base32Alphabet[(buffer << (5 - bits)) & 0x1f]);
        return output.ToString();
    }

    private static byte[] DecodeBase32(string value)
    {
        var output = new List<byte>(value.Length * 5 / 8);
        var buffer = 0;
        var bits = 0;
        foreach (var character in value)
        {
            if (char.IsWhiteSpace(character) || character == '=') continue;
            var index = Base32Alphabet.IndexOf(char.ToUpperInvariant(character));
            if (index < 0) throw new FormatException("The stored MFA secret is invalid.");
            buffer = (buffer << 5) | index;
            bits += 5;
            if (bits >= 8)
            {
                bits -= 8;
                output.Add((byte)((buffer >> bits) & 0xff));
                buffer &= (1 << bits) - 1;
            }
        }
        return output.ToArray();
    }
}
