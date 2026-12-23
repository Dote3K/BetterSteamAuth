using BetterSteamAuth.Steam;
using ZXing;
using ZXing.QrCode;

namespace BetterSteamAuth.Tests.Steam;

public class SignInApprovalsTests
{
    [Fact]
    public void Signature_matches_an_independent_implementation()
    {
        // Computed with Python: hmac.new(bytes(range(20)), struct.pack('<HQQ', 1, client_id, steam_id), sha256).
        byte[] signature = SignInApprovals.Sign("AAECAwQFBgcICQoLDA0ODxAREhM=", 1, 0xF123456789ABCDEF, 76561197960287930);

        Assert.Equal("01319c54094c6ba9821af0ecc51d1036efe1f3050b7cebc5b350a2b4ebd42c99", Convert.ToHexStringLower(signature));
    }

    [Theory]
    [InlineData("https://s.team/q/1/2372462679780599330", 1, 2372462679780599330UL)]
    [InlineData("https://s.team/q/1/18446744073709551615?x=1", 1, ulong.MaxValue)]
    public void Reads_steam_qr_text(string text, int version, ulong clientId)
        => Assert.Equal((version, clientId), SignInApprovals.ReadQrText(text));

    [Theory]
    [InlineData(null)]
    [InlineData("https://s.team/q/1/")]
    [InlineData("https://s.team/p/1/123")]
    [InlineData("https://s.team.example/q/1/123")]
    [InlineData("https://example.com/https://s.team/q/1/123")]
    [InlineData("https://s.team/q/1/123/extra")]
    [InlineData("https://s.team/q/1/123\n")]
    [InlineData("https://s.team/q/70000/123")]
    [InlineData("https://s.team/q/1/99999999999999999999")]
    public void Ignores_other_qr_text(string? text) => Assert.Null(SignInApprovals.ReadQrText(text));

    [Theory]
    [InlineData("Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/143.0.0.0 Safari/537.36", "Chrome", "Windows")]
    [InlineData("Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/143.0.0.0 Safari/537.36 Edg/143.0.0.0", "Edge", "Windows")]
    [InlineData("Mozilla/5.0 (X11; Linux x86_64; rv:140.0) Gecko/20100101 Firefox/140.0", "Firefox", "Linux")]
    [InlineData("Mozilla/5.0 (iPhone; CPU iPhone OS 18_0 like Mac OS X) AppleWebKit/605.1.15 (KHTML, like Gecko) Version/18.0 Mobile/15E148 Safari/604.1", "Safari", "iPhone")]
    [InlineData("Mozilla/5.0 (Linux; Android 15) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/143.0.0.0 Mobile Safari/537.36", "Chrome", "Android")]
    [InlineData("Mozilla/5.0 (something new)", null, null)]
    public void Reads_browser_and_system_from_a_user_agent(string device, string? browser, string? system)
        => Assert.Equal((browser, system), SignInApprovals.ReadUserAgent(device));

    [Fact]
    public void Device_names_are_not_user_agents() => Assert.Null(SignInApprovals.ReadUserAgent("DESKTOP-ABC123"));

    [Fact]
    public void Finds_a_steam_code_inside_a_screenshot()
    {
        byte[] screen = Screen(1280, 720);
        Draw(screen, 1280, "https://s.team/q/1/2372462679780599330", x: 700, y: 300, size: 200);

        Assert.Equal([(1, 2372462679780599330UL)], SteamQrCode.Find(screen, 1280, 720));
    }

    [Fact]
    public void Finds_both_codes_when_there_are_two()
    {
        byte[] screen = Screen(1280, 720);
        Draw(screen, 1280, "https://s.team/q/1/111111111111111111", x: 100, y: 200, size: 220);
        Draw(screen, 1280, "https://s.team/q/1/222222222222222222", x: 800, y: 200, size: 220);

        Assert.Equal([111111111111111111UL, 222222222222222222UL], SteamQrCode.Find(screen, 1280, 720).Select(c => c.ClientId).Order());
    }

    [Fact]
    public void Ignores_codes_that_are_not_steams()
    {
        byte[] screen = Screen(600, 400);
        Draw(screen, 600, "https://example.com/q/1/123", x: 100, y: 80, size: 220);

        Assert.Empty(SteamQrCode.Find(screen, 600, 400));
        Assert.Empty(SteamQrCode.Find(Screen(600, 400), 600, 400));
    }

    private static byte[] Screen(int width, int height)
    {
        byte[] pixels = new byte[width * height * 4];
        Array.Fill(pixels, (byte)0xF0);
        return pixels;
    }

    private static void Draw(byte[] screen, int width, string text, int x, int y, int size)
    {
        var code = new QRCodeWriter().encode(text, BarcodeFormat.QR_CODE, size, size);
        for (int row = 0; row < code.Height; row++)
        {
            for (int column = 0; column < code.Width; column++)
            {
                int at = (((y + row) * width) + x + column) * 4;
                screen.AsSpan(at, 3).Fill(code[column, row] ? (byte)0x18 : (byte)0xFF);
            }
        }
    }
}
