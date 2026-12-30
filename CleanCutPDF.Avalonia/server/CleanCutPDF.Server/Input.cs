using System.Globalization;
using System.Net.Mail;
using System.Security.Cryptography;
using System.Text;

namespace CleanCutPDF.Server;

/// <summary>Checks on everything that arrives from outside.</summary>
public static class Input
{
    public static string Line(string? value, string label, int max, bool required = true)
    {
        var text = (value ?? "").Trim();
        if (required && text.Length == 0)
        {
            throw ApiException.Invalid($"{label} is required.");
        }

        return text.Length > max ? throw ApiException.Invalid($"{label} can be at most {max} characters.")
            : text.Any(IsUnsafe) ? throw ApiException.Invalid($"{label} contains characters that are not allowed.")
            : text;
    }

    public static string Text(string? value, string label, int max, bool required = false)
    {
        var text = (value ?? "").Replace("\r\n", "\n").Trim();
        if (required && text.Length == 0)
        {
            throw ApiException.Invalid($"{label} is required.");
        }

        return text.Length > max ? throw ApiException.Invalid($"{label} can be at most {max:N0} characters.")
            : text.Any(c => c is not ('\n' or '\t') && IsUnsafe(c)) ? throw ApiException.Invalid($"{label} contains characters that are not allowed.")
            : text;
    }

    public static string Email(string? value, bool required = true)
    {
        var text = Line(value, "Email", 254, required);
        return text.Length == 0 || (MailAddress.TryCreate(text, out var address) && address.Address == text && address.Host.Contains('.'))
            ? text
            : throw ApiException.Invalid("Enter a valid email address.");
    }

    /// <summary>An identifier the app made up so that sending the same thing twice is recognized.</summary>
    public static string ClientId(string? value) =>
        Guid.TryParseExact(value, "N", out var id) ? id.ToString("N") : throw ApiException.Invalid("The request identifier is not valid.");

    public static string Sha256Hex(string? value, string label) =>
        value is { Length: 64 } && value.All(char.IsAsciiHexDigit) ? value.ToLowerInvariant() : throw ApiException.Invalid($"{label} is not valid.");

    public static string PublicKey(string? value)
    {
        try
        {
            using var rsa = RSA.Create();
            var bytes = Convert.FromBase64String(value is { Length: < 2000 } ? value : "");
            rsa.ImportSubjectPublicKeyInfo(bytes, out var read);
            if (read == bytes.Length && rsa.KeySize is >= 2048 and <= 4096)
            {
                return Convert.ToBase64String(bytes);
            }
        }
        catch (Exception error) when (error is FormatException or CryptographicException)
        {
            // Reported below.
        }

        throw ApiException.Invalid("The request's encryption key is not valid.");
    }

    public static string Hash(string text) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text)));

    public static bool SameHash(string left, string right) =>
        CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(left), Encoding.ASCII.GetBytes(right));

    public static string NewId(string prefix) => $"{prefix}-{RandomNumberGenerator.GetHexString(12)}";

    /// <summary>Control characters, and the invisible ones that can make text read differently from what it is.</summary>
    private static bool IsUnsafe(char c) => char.IsControl(c)
        || c is '\u200E' or '\u200F' or (>= '\u202A' and <= '\u202E') or (>= '\u2066' and <= '\u2069')
        || CharUnicodeInfo.GetUnicodeCategory(c) is UnicodeCategory.LineSeparator or UnicodeCategory.ParagraphSeparator;
}
