namespace BetterSteamAuth.Steam;

/// <summary>Finds Steam's sign-in QR codes in an image that is already in memory. Any other code is ignored.</summary>
public static class SteamQrCode
{
    /// <inheritdoc cref="QrImage.ReadTexts"/>
    /// <returns>The different Steam codes in the image; empty when there is none.</returns>
    public static IReadOnlyList<(int Version, ulong ClientId)> Find(byte[] bgra, int width, int height)
        => [.. QrImage.ReadTexts(bgra, width, height).Select(SignInApprovals.ReadQrText).OfType<(int, ulong)>().Distinct()];
}
