using Microsoft.AspNetCore.DataProtection;

namespace K_Sweet_Kreations_Co_Backend_API.Services;

// Uses the established ASP.NET protected, expiring-token implementation. The payload is
// scoped to the same single guest record group as its existing private tracking code.
public static class GuestEmailAccess
{
    public const string Prefix = "link.";
    private const string Purpose = "KSweet.GuestEmailAccess.v1";
    public static string Create(IDataProtectionProvider provider, string hash) => Prefix +
        provider.CreateProtector(Purpose).ToTimeLimitedDataProtector().Protect(hash, TimeSpan.FromDays(14));
    public static string? Resolve(string? value, IDataProtectionProvider? provider)
    {
        if (string.IsNullOrWhiteSpace(value) || value.Length > 2048) return null;
        if (!value.StartsWith(Prefix, StringComparison.Ordinal))
        {
            var code = GuestTracking.Normalize(value);
            return code == null ? null : GuestTracking.Hash(code);
        }
        if (provider == null) return null;
        try
        {
            var hash = provider.CreateProtector(Purpose).ToTimeLimitedDataProtector().Unprotect(value[Prefix.Length..]);
            return hash.Length == 64 && hash.All(c => char.IsAsciiHexDigit(c)) ? hash : null;
        }
        catch (Exception e) when (e is System.Security.Cryptography.CryptographicException or FormatException or ArgumentException) { return null; }
    }
    public static string? Url(string origin, string? hash, IDataProtectionProvider? provider) =>
        hash == null || provider == null ? null : origin.TrimEnd('/') + "/#track/" + Create(provider, hash);
}
