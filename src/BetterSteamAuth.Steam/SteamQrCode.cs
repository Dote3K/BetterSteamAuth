using ZXing;
using ZXing.Common;

namespace BetterSteamAuth.Steam;

/// <summary>Finds Steam's sign-in QR codes in an image that is already in memory. Any other code is ignored.</summary>
public static class SteamQrCode
{
    /// <param name="bgra">Pixels, 4 bytes each (blue, green, red, alpha), rows without padding.</param>
    /// <returns>The different Steam codes in the image; empty when there is none.</returns>
    public static IReadOnlyList<(int Version, ulong ClientId)> Find(byte[] bgra, int width, int height)
    {
        ArgumentNullException.ThrowIfNull(bgra);
        ArgumentOutOfRangeException.ThrowIfNotEqual(bgra.Length, checked(width * height * 4));

        var source = new RGBLuminanceSource(bgra, width, height, RGBLuminanceSource.BitmapFormat.BGRA32);
        var reader = new BarcodeReaderGeneric
        {
            Options = new DecodingOptions { PossibleFormats = [BarcodeFormat.QR_CODE], TryHarder = true, TryInverted = true },
        };

        // The reader for several codes sometimes misses one that the single reader finds.
        var results = reader.DecodeMultiple(source) ?? [];
        if (results.Length == 0 && reader.Decode(source) is { } single)
        {
            results = [single];
        }

        return [.. results.Select(r => SignInApprovals.ReadQrText(r.Text)).OfType<(int, ulong)>().Distinct()];
    }
}
