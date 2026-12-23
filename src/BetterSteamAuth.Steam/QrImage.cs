using ZXing;
using ZXing.Common;

namespace BetterSteamAuth.Steam;

/// <summary>Reads the QR codes in an image that is already in memory.</summary>
public static class QrImage
{
    /// <param name="bgra">Pixels, 4 bytes each (blue, green, red, alpha), rows without padding.</param>
    /// <returns>The different texts found; empty when there is no code.</returns>
    public static IReadOnlyList<string> ReadTexts(byte[] bgra, int width, int height)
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

        return [.. results.Select(r => r.Text).Where(t => !string.IsNullOrEmpty(t)).Distinct(StringComparer.Ordinal)];
    }
}
