using BetterSteamAuth.Core.Guard;

namespace BetterSteamAuth.Tests.Core;

public sealed class TotpKeyTests
{
    // RFC 6238, appendix B: the seeds are "1234567890" repeated to 20, 32 and 64 bytes.
    private const string Seed20 = "GEZDGNBVGY3TQOJQGEZDGNBVGY3TQOJQ";
    private const string Seed32 = "GEZDGNBVGY3TQOJQGEZDGNBVGY3TQOJQGEZDGNBVGY3TQOJQGEZA";
    private const string Seed64 = "GEZDGNBVGY3TQOJQGEZDGNBVGY3TQOJQGEZDGNBVGY3TQOJQGEZDGNBVGY3TQOJQGEZDGNBVGY3TQOJQGEZDGNBVGY3TQOJQGEZDGNA";

    [Theory]
    [InlineData(Seed20, "SHA1", 59, "94287082")]
    [InlineData(Seed20, "SHA1", 20000000000, "65353130")]
    [InlineData(Seed32, "SHA256", 1111111109, "68084774")]
    [InlineData(Seed64, "SHA512", 1234567890, "93441116")]
    public void Codes_match_the_standard(string secret, string algorithm, long time, string code)
    {
        var key = TotpKey.TryParse($"otpauth://totp/Example:me?secret={secret}&algorithm={algorithm}&digits=8", out _);
        Assert.Equal(code, key!.CodeAt(time));

        // What is stored makes the same codes.
        Assert.Equal(code, TotpKey.TryParse(key.ToLink(), out _)!.CodeAt(time));
    }

    [Fact]
    public void A_bare_key_can_be_typed_with_spaces_dashes_and_lower_case()
    {
        var key = TotpKey.TryParse(" gezd gnbv-gy3t qojq gezd gnbv gy3t qojq ", out var error);
        Assert.Equal((TotpKeyError.None, "287082", 1), (error, key!.CodeAt(59), key.SecondsLeft(59)));
        Assert.Null(key.Label);
    }

    [Theory]
    [InlineData("otpauth://totp/Fake%20Mail:me%40example.com?secret=GEZDGNBV&issuer=Fake+Mail", "Fake Mail")]
    [InlineData("otpauth://totp/Fake%20Mail:me%40example.com?secret=GEZDGNBV", "Fake Mail")]
    [InlineData("otpauth://totp/?secret=GEZDGNBV", null)]
    public void The_label_names_the_site(string link, string? label)
        => Assert.Equal(label, TotpKey.TryParse(link, out _)!.Label);

    [Theory]
    [InlineData("", TotpKeyError.Invalid)]
    [InlineData("not a key!", TotpKeyError.Invalid)]
    [InlineData("GEZDGNBV1", TotpKeyError.Invalid)]
    [InlineData("GEZDGNBVA", TotpKeyError.Invalid)]
    [InlineData("https://example.com/?secret=GEZDGNBV", TotpKeyError.Invalid)]
    [InlineData("otpauth://totp/Example", TotpKeyError.Invalid)]
    [InlineData("otpauth://hotp/Example?secret=GEZDGNBV&counter=1", TotpKeyError.Unsupported)]
    [InlineData("otpauth://totp/Example?secret=GEZDGNBV&algorithm=MD5", TotpKeyError.Unsupported)]
    [InlineData("otpauth://totp/Example?secret=GEZDGNBV&digits=5", TotpKeyError.Unsupported)]
    [InlineData("otpauth://totp/Example?secret=GEZDGNBV&period=0", TotpKeyError.Unsupported)]
    public void Anything_else_is_refused_with_a_reason(string text, TotpKeyError expected)
    {
        Assert.Null(TotpKey.TryParse(text, out var error));
        Assert.Equal(expected, error);
    }
}
