using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Avalonia.Threading;
using BetterSteamAuth.App.Resources;
using BetterSteamAuth.Core.Accounts;
using BetterSteamAuth.Steam;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using SteamKit2;

namespace BetterSteamAuth.App.ViewModels;

/// <summary>
/// Re-login for one account. The password is sent to Steam through the account's own
/// connection and only kept if "Remember password" is ticked; the resulting tokens go into the maFile.
/// </summary>
public sealed partial class LoginViewModel : ObservableObject
{
    private static readonly CompositeFormat TitleFormat = CompositeFormat.Parse(Strings.SignInTitleFormat);

    private readonly ShellViewModel _shell;
    private readonly ulong _steamId;
    private readonly Action _done;
    private TaskCompletionSource<string?>? _emailCode;

    public LoginViewModel(ShellViewModel shell, ulong steamId, string accountName, Action done)
    {
        _shell = shell;
        _done = done;
        _steamId = steamId;
        AccountName = accountName;
        Title = string.Format(CultureInfo.CurrentCulture, TitleFormat, accountName);
        CanRememberPassword = shell.Vault?.CanSaveSteamPasswords == true;
        RememberPassword = CanRememberPassword && shell.Vault!.HasSteamPassword(steamId);
    }

    /// <summary>Saving the Steam password needs an app password (it's encrypted with the data key).</summary>
    public bool CanRememberPassword { get; }

    [ObservableProperty]
    public partial bool RememberPassword { get; set; }

    public string AccountName { get; }

    public string Title { get; }

    [ObservableProperty]
    public partial string Password { get; set; } = "";

    [ObservableProperty]
    public partial string EmailCode { get; set; } = "";

    [ObservableProperty]
    public partial bool NeedsEmailCode { get; private set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsIdle), nameof(SignInLabel))]
    public partial bool IsBusy { get; private set; }

    public bool IsIdle => !IsBusy;

    public string SignInLabel => IsBusy ? Strings.SigningIn : Strings.SignIn;

    [ObservableProperty]
    public partial string? Error { get; private set; }

    partial void OnPasswordChanged(string value) => Error = null;

    [RelayCommand]
    private async Task SignInAsync()
    {
        if (IsBusy || string.IsNullOrEmpty(Password) || _shell.Vault is not { } vault)
        {
            return;
        }

        IsBusy = true;
        Error = null;
        try
        {
            var maFile = vault.Load(_steamId);
            byte[]? sharedSecret = string.IsNullOrEmpty(maFile.SharedSecret) ? null : Convert.FromBase64String(maFile.SharedSecret);
            var connection = _shell.ConnectionFor(_steamId);
            try
            {
                var tokens = await SteamLogin.LoginAsync(connection, AccountName, Password, sharedSecret, AskEmailCodeAsync, vault.GetDeviceProfile(_steamId))
                    .ConfigureAwait(true);
                ApplyTokens(maFile, tokens);
                vault.Save(maFile);
                if (CanRememberPassword)
                {
                    // Optional automatic sign-in.
                    vault.SetSteamPassword(_steamId, RememberPassword ? Password : null);
                    _shell.SetAutoSignInPaused(_steamId, paused: false);
                }
            }
            finally
            {
                if (sharedSecret is not null)
                {
                    CryptographicOperations.ZeroMemory(sharedSecret);
                }
            }

            Password = "";
            _shell.Monitor.Retry(_steamId);
            _done();
        }
        catch (LoginFailedException ex)
        {
            Error = ex.Result switch
            {
                EResult.InvalidPassword => Strings.WrongPassword,
                EResult.RateLimitExceeded or EResult.AccountLoginDeniedThrottle => Strings.LoginRateLimited,
                EResult.TwoFactorCodeMismatch or EResult.InvalidLoginAuthCode => Strings.LoginCodeRejected,
                _ => ex.Message,
            };
        }
        catch (RateLimitedException)
        {
            Error = Strings.LoginRateLimited;
        }
        catch (HttpRequestException)
        {
            Error = Strings.LoginNetwork;
        }
        catch (OperationCanceledException)
        {
            // The email code prompt was cancelled.
        }
        finally
        {
            NeedsEmailCode = false;
            IsBusy = false;
        }
    }

    [RelayCommand]
    private void SubmitEmailCode()
    {
        if (!string.IsNullOrWhiteSpace(EmailCode))
        {
            _emailCode?.TrySetResult(EmailCode);
        }
    }

    [RelayCommand]
    private void Cancel()
    {
        _emailCode?.TrySetResult(null);
        _done();
    }

    // Steam calls this from a background thread, so the prompt runs on the UI thread.
    private Task<string?> AskEmailCodeAsync(GuardChallenge challenge) =>
        Dispatcher.UIThread.InvokeAsync(async () =>
        {
            _emailCode = new TaskCompletionSource<string?>();
            EmailCode = "";
            NeedsEmailCode = true;
            IsBusy = false;
            string? code = await _emailCode.Task.ConfigureAwait(true);
            NeedsEmailCode = false;
            IsBusy = true;
            return code;
        });

    /// <summary>Puts new sign-in tokens into the maFile's session (the caller saves it).</summary>
    internal static void ApplyTokens(MaFile maFile, LoginTokens tokens)
    {
        maFile.Session ??= new MaFileSession();
        maFile.Session.SteamId = tokens.SteamId;
        maFile.Session.AccessToken = tokens.AccessToken;
        maFile.Session.RefreshToken = tokens.RefreshToken;
        maFile.Session.SessionId ??= Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(12));
    }
}
