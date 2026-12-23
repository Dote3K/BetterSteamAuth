using System.Globalization;
using OtpNet;

namespace BetterSteamAuth.Core.Guard;

public enum TotpKeyError
{
    None,

    /// <summary>Not a base32 key or an <c>otpauth://</c> link.</summary>
    Invalid,

    /// <summary>A valid link for codes this app can't make, e.g. counter-based ones (HOTP).</summary>
    Unsupported,
}

/// <summary>A standard 2FA key (TOTP, RFC 6238) of any site, with the settings its codes are made with.</summary>
public sealed class TotpKey
{
    private const string Scheme = "otpauth://";

    private readonly byte[] _secret;
    private readonly OtpHashMode _hash;
    private readonly int _digits;
    private readonly int _period;

    private TotpKey(byte[] secret, OtpHashMode hash, int digits, int period, string? label)
    {
        _secret = secret;
        _hash = hash;
        _digits = digits;
        _period = period;
        Label = label;
    }

    /// <summary>The site or account named in the link, to suggest a title; null for a bare key.</summary>
    public string? Label { get; }

    /// <summary>Reads a base32 key (spaces, dashes and case don't matter) or an <c>otpauth://totp/</c> link.</summary>
    public static TotpKey? TryParse(string? text, out TotpKeyError error)
    {
        text = text?.Trim() ?? "";
        error = TotpKeyError.Invalid;
        if (!text.StartsWith(Scheme, StringComparison.OrdinalIgnoreCase))
        {
            return Create(text, OtpHashMode.Sha1, 6, 30, null, ref error);
        }

        if (!Uri.TryCreate(text, UriKind.Absolute, out var uri))
        {
            return null;
        }

        var query = ReadQuery(uri);
        if (!uri.Host.Equals("totp", StringComparison.OrdinalIgnoreCase)
            || ReadHash(query.GetValueOrDefault("algorithm")) is not { } hash
            || !TryReadNumber(query, "digits", 6, 6, 8, out int digits)
            || !TryReadNumber(query, "period", 30, 1, 3600, out int period))
        {
            error = TotpKeyError.Unsupported;
            return null;
        }

        string path = Uri.UnescapeDataString(uri.AbsolutePath).Trim('/', ' ');
        string? label = query.GetValueOrDefault("issuer") is { Length: > 0 } issuer ? issuer : path.Split(':')[0].Trim();
        return Create(query.GetValueOrDefault("secret") ?? "", hash, digits, period, label.Length > 0 ? label : null, ref error);
    }

    /// <summary>The code at a Unix time, without spaces.</summary>
    public string CodeAt(long unixSeconds)
        => new Totp(_secret, _period, _hash, _digits).ComputeTotp(DateTimeOffset.FromUnixTimeSeconds(unixSeconds).UtcDateTime);

    /// <summary>Seconds until the next code.</summary>
    public int SecondsLeft(long unixSeconds) => _period - (int)(unixSeconds % _period);

    /// <summary>The key as a link that <see cref="TryParse"/> reads back. It contains the secret.</summary>
    public string ToLink() => string.Create(
        CultureInfo.InvariantCulture,
        $"{Scheme}totp/?secret={Base32Encoding.ToString(_secret).TrimEnd('=')}&algorithm={_hash.ToString().ToUpperInvariant()}&digits={_digits}&period={_period}");

    private static TotpKey? Create(string secret, OtpHashMode hash, int digits, int period, string? label, ref TotpKeyError error)
    {
        string key = new([.. secret.Where(c => !char.IsWhiteSpace(c) && c != '-')]);
        key = key.TrimEnd('=').ToUpperInvariant();

        // Base32 lengths that can't come from whole bytes are typing mistakes.
        if (key.Length == 0 || key.Any(c => c is not ((>= 'A' and <= 'Z') or (>= '2' and <= '7'))) || key.Length % 8 is 1 or 3 or 6)
        {
            return null;
        }

        error = TotpKeyError.None;
        return new TotpKey(Base32Encoding.ToBytes(key), hash, digits, period, label);
    }

    private static Dictionary<string, string> ReadQuery(Uri uri)
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (string part in uri.Query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            int split = part.IndexOf('=', StringComparison.Ordinal);
            if (split > 0)
            {
                result[part[..split]] = Uri.UnescapeDataString(part[(split + 1)..].Replace('+', ' '));
            }
        }

        return result;
    }

    private static OtpHashMode? ReadHash(string? name) => name?.ToUpperInvariant() switch
    {
        null or "" or "SHA1" => OtpHashMode.Sha1,
        "SHA256" => OtpHashMode.Sha256,
        "SHA512" => OtpHashMode.Sha512,
        _ => null,
    };

    private static bool TryReadNumber(Dictionary<string, string> query, string name, int fallback, int min, int max, out int value)
    {
        value = fallback;
        return !query.TryGetValue(name, out string? text)
               || (int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out value) && value >= min && value <= max);
    }
}
