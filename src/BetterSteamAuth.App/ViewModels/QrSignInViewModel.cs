using System.Globalization;
using System.Text;
using BetterSteamAuth.App.Resources;
using BetterSteamAuth.App.Services;
using BetterSteamAuth.Steam;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace BetterSteamAuth.App.ViewModels;

/// <summary>
/// Signs another device in to one account with the QR code it shows. The code comes only from an image the user pastes;
/// the app never looks at the screen, and the image is dropped once it is read.
/// </summary>
public sealed partial class QrSignInViewModel(ShellViewModel shell, ulong steamId, string accountName, Action<string?> leave) : ObservableObject, IDisposable
{
    private static readonly CompositeFormat TitleFormat = CompositeFormat.Parse(Strings.QrSignInTitleFormat);

    private readonly CancellationTokenSource _cts = new();

    public string Title { get; } = string.Format(CultureInfo.CurrentCulture, TitleFormat, accountName);

    [ObservableProperty]
    public partial bool IsReading { get; private set; }

    [ObservableProperty]
    public partial string? Error { get; private set; }

    [RelayCommand]
    private void Back() => leave(null);

    [RelayCommand]
    private async Task PasteAsync()
    {
        IsReading = true;
        Error = null;
        try
        {
            Error = await ReadAsync().ConfigureAwait(true);
        }
        finally
        {
            IsReading = false;
        }
    }

    public void Dispose()
    {
        _cts.Cancel();
        _cts.Dispose();
    }

    /// <summary>Opens the review page, or returns why it can't.</summary>
    private async Task<string?> ReadAsync()
    {
        var token = _cts.Token;
        if (await shell.Platform.ReadClipboardImageAsync().ConfigureAwait(true) is not { } image)
        {
            return Strings.QrNoImage;
        }

        try
        {
            var codes = await Task.Run(() => SteamQrCode.Find(image.Bgra, image.Width, image.Height), token).ConfigureAwait(true);
            if (codes.Count != 1)
            {
                return codes.Count == 0 ? Strings.QrNotFound : Strings.QrSeveral;
            }

            var request = await shell.SignIns.GetAsync(steamId, codes[0].Version, codes[0].ClientId, token).ConfigureAwait(true);
            if (!token.IsCancellationRequested)
            {
                shell.ShowSignInReview(
                    steamId, accountName, request, fromQrCode: true,
                    back: () => shell.ShowQrSignIn(steamId, accountName, leave),
                    done: leave);
            }

            return null;
        }
        catch (Exception ex) when (SignInRequests.IsExpected(ex))
        {
            return ex is SignInGoneException ? Strings.QrExpired : SignInText.Problem(ex);
        }
    }
}
