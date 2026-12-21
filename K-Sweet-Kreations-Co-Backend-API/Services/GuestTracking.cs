using System.Security.Cryptography;
using System.Text;

namespace K_Sweet_Kreations_Co_Backend_API.Services;

// Guest orders and quote requests are reached with a random tracking code instead of an account.
// Codes are 12 Crockford base32 characters (60 random bits), shown once and stored only as a hash.
public static class GuestTracking
{
    private const string Alphabet = "0123456789ABCDEFGHJKMNPQRSTVWXYZ";
    public const int Length = 12;

    public static string NewCode()
    {
        Span<byte> bytes = stackalloc byte[Length];
        RandomNumberGenerator.Fill(bytes);
        var code = new char[Length];
        for (var i = 0; i < Length; i++) code[i] = Alphabet[bytes[i] & 31];
        return new string(code);
    }

    // Accepts what people type or paste: any case, spaces/dashes, and the usual look-alikes.
    public static string? Normalize(string? input)
    {
        if (string.IsNullOrWhiteSpace(input)) return null;
        var builder = new StringBuilder(Length);
        foreach (var raw in input.ToUpperInvariant())
        {
            var c = raw switch { 'O' => '0', 'I' or 'L' => '1', _ => raw };
            if (c is ' ' or '-') continue;
            if (!Alphabet.Contains(c)) return null;
            builder.Append(c);
        }
        return builder.Length == Length ? builder.ToString() : null;
    }

    public static string Hash(string normalizedCode) =>
        Convert.ToHexString(SHA256.HashData(Encoding.ASCII.GetBytes(normalizedCode)));

    // Shown to people as XXXX-XXXX-XXXX.
    public static string Format(string code) => $"{code[..4]}-{code[4..8]}-{code[8..]}";
}
