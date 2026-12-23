using System.Globalization;
using System.Text;
using BetterSteamAuth.App.Resources;
using BetterSteamAuth.App.Services;
using BetterSteamAuth.Steam;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace BetterSteamAuth.App.ViewModels;

/// <summary>Who is asking to sign in and from where, then Approve or Deny. The only place a sign-in can be approved.</summary>
public sealed partial class SignInReviewViewModel : ObservableObject
{
    private static readonly CompositeFormat TitleFormat = CompositeFormat.Parse(Strings.SignInRequestTitleFormat);
    private static readonly CompositeFormat SignedInFormat = CompositeFormat.Parse(Strings.SignedInOnFormat);

    private readonly ShellViewModel _shell;
    private readonly ulong _steamId;
    private readonly SignInRequest _request;
    private readonly bool _fromQrCode;
    private readonly Action _back;
    private readonly Action<string> _done;

    /// <param name="done">Leaves the page after an answer, with one line about it.</param>
    public SignInReviewViewModel(
        ShellViewModel shell, ulong steamId, string accountName, SignInRequest request, bool fromQrCode, Action back, Action<string> done)
    {
        _shell = shell;
        _steamId = steamId;
        _request = request;
        _fromQrCode = fromQrCode;
        _back = back;
        _done = done;
        Title = string.Format(CultureInfo.CurrentCulture, TitleFormat, accountName);
        Device = SignInText.Device(request);
        Kind = fromQrCode ? Strings.KindQrCode : SignInText.Kind(request);
        Place = SignInText.Place(request) ?? Strings.Unknown;
        IpAddress = request.IpAddress ?? Strings.Unknown;

        // With a proxy, Steam compares the request with the proxy's place, which says nothing.
        bool otherPlace = request.OtherPlace && shell.Vault?.GetAccountProxyId(steamId) is null;
        Warning = request.HighUsage ? Strings.SignInHighUsage
            : otherPlace ? Strings.SignInOtherPlace
            : fromQrCode ? Strings.SignInQrWarning
            : request.FirstTime ? Strings.SignInFirstTime
            : null;
    }

    public string Title { get; }

    public string Device { get; }

    public string Kind { get; }

    public string Place { get; }

    public string IpAddress { get; }

    /// <summary>The most important reason to be careful, or null.</summary>
    public string? Warning { get; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanAnswer))]
    public partial bool IsSending { get; private set; }

    /// <summary>Expired or answered elsewhere: nothing left to do but go back.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanAnswer))]
    public partial bool IsGone { get; private set; }

    public bool CanAnswer => !IsSending && !IsGone;

    [ObservableProperty]
    public partial string? Error { get; private set; }

    [RelayCommand]
    private void Back()
    {
        if (!IsSending)
        {
            _back();
        }
    }

    [RelayCommand]
    private Task ApproveAsync() => AnswerAsync(approve: true);

    [RelayCommand]
    private Task DenyAsync() => AnswerAsync(approve: false);

    private async Task AnswerAsync(bool approve)
    {
        if (!CanAnswer)
        {
            return;
        }

        IsSending = true;
        Error = null;
        try
        {
            await _shell.SignIns.RespondAsync(_steamId, _request, approve).ConfigureAwait(true);
        }
        catch (Exception ex) when (SignInRequests.IsExpected(ex))
        {
            IsGone = ex is SignInGoneException;
            Error = SignInText.Problem(ex);
            return;
        }
        finally
        {
            IsSending = false;
        }

        // Locked while the answer was on its way: stay on the unlock page.
        if (_shell.CurrentPage == this)
        {
            _done(approve ? string.Format(CultureInfo.CurrentCulture, SignedInFormat, Device)
                : _fromQrCode ? Strings.SignInDenied : Strings.SignInDeniedPassword);
        }
    }
}
