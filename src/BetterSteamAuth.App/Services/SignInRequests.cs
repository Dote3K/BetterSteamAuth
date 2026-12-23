using BetterSteamAuth.App.ViewModels;
using BetterSteamAuth.Core.Accounts;
using BetterSteamAuth.Steam;
using BetterSteamAuth.Storage;

namespace BetterSteamAuth.App.Services;

/// <summary>
/// Sign-ins waiting for an account's approval. Asked for only when the user selects the account or refreshes, never on
/// a timer, and answered only from the user's own click.
/// </summary>
public sealed class SignInRequests(ShellViewModel shell)
{
    private readonly Dictionary<ulong, IReadOnlyList<SignInRequest>> _latest = [];

    /// <summary>What the last check of this account found.</summary>
    public IReadOnlyList<SignInRequest> Latest(ulong steamId) => _latest.GetValueOrDefault(steamId) ?? [];

    /// <summary>Asks Steam again. Returns false when that failed; the previous answer is then dropped.</summary>
    public async Task<bool> CheckAsync(ulong steamId, CancellationToken cancellationToken)
    {
        // The app's own sign-in would show up as a request.
        if (shell.IsSigningIn(steamId))
        {
            return true;
        }

        try
        {
            var found = await SampleMode.Or(
                async () =>
                {
                    var (connection, maFile) = await OpenAsync(steamId, cancellationToken).ConfigureAwait(true);
                    return await SignInApprovals.ListAsync(connection, maFile.Session!.AccessToken!, cancellationToken).ConfigureAwait(true);
                },
                () => Samples.List(steamId)).ConfigureAwait(true);
            _latest[steamId] = shell.IsSigningIn(steamId) ? [] : found;
            return true;
        }
        catch (Exception ex) when (IsExpected(ex))
        {
            _latest.Remove(steamId);
            return false;
        }
    }

    /// <summary>The sign-in a QR code stands for.</summary>
    public Task<SignInRequest> GetAsync(ulong steamId, int version, ulong clientId, CancellationToken cancellationToken)
        => SampleMode.Or(
            async () =>
            {
                var (connection, maFile) = await OpenAsync(steamId, cancellationToken).ConfigureAwait(true);
                return await SignInApprovals.GetAsync(connection, maFile.Session!.AccessToken!, clientId, version, cancellationToken).ConfigureAwait(true);
            },
            () => Samples.Get(clientId));

    /// <summary>Sends the answer and writes it to the account's history (without the IP address).</summary>
    /// <exception cref="SignInGoneException">It expired or was already answered.</exception>
    public async Task RespondAsync(ulong steamId, SignInRequest request, bool approve)
    {
        ArgumentNullException.ThrowIfNull(request);
        bool ok = false;
        bool gone = false;
        try
        {
            ok = await SampleMode.Or(
                async () =>
                {
                    var (connection, maFile) = await OpenAsync(steamId, CancellationToken.None).ConfigureAwait(true);
                    await SignInApprovals.RespondAsync(connection, maFile.Session!.AccessToken!, maFile.SharedSecret!, request, approve).ConfigureAwait(true);
                    return true;
                },
                () => Samples.Respond(request)).ConfigureAwait(true);
        }
        catch (SignInGoneException)
        {
            gone = true;
            throw;
        }
        finally
        {
            if (ok || gone)
            {
                _latest[steamId] = [.. Latest(steamId).Where(r => r.ClientId != request.ClientId)];
            }

            if (!gone && shell.Vault is { IsUnlocked: true } vault)
            {
                vault.LogConfirmation(
                    steamId, request.ClientId, HistoryItemViewModel.SignInType, SignInText.Device(request), approve, automatic: false,
                    ok ? HistoryOutcome.Done : HistoryOutcome.Failed, SignInText.Place(request));
            }
        }
    }

    public void Clear() => _latest.Clear();

    /// <summary>Failures the user can do something about; anything else is a bug and is reported as one.</summary>
    public static bool IsExpected(Exception ex)
        => ex is HttpRequestException or TaskCanceledException or SessionExpiredException or LoginFailedException or SignInGoneException;

    private async Task<(AccountConnection Connection, MaFile MaFile)> OpenAsync(ulong steamId, CancellationToken cancellationToken)
    {
        if (shell.Vault is not { IsUnlocked: true } vault)
        {
            throw new SessionExpiredException();
        }

        var maFile = vault.Load(steamId);
        var connection = shell.ConnectionFor(steamId);
        if (await WebSession.EnsureAsync(connection, maFile.Session, cancellationToken).ConfigureAwait(true) && vault.IsUnlocked)
        {
            vault.Save(maFile);
        }

        return (connection, maFile);
    }

    /// <summary>Fake sign-ins for trying the pages without a real account; used only in sample mode.</summary>
    private static class Samples
    {
        private const string Browser = "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/143.0.0.0 Safari/537.36";

        public static IReadOnlyList<SignInRequest> List(ulong steamId) => (steamId % 10) switch
        {
            1 or 2 => [Create(100 + (steamId % 10))],
            3 => throw new HttpRequestException("Sample failure."),
            4 => [Create(1)],
            _ => [],
        };

        public static SignInRequest Get(ulong clientId) => clientId == 1 ? throw new SignInGoneException() : Create(clientId);

        public static bool Respond(SignInRequest request) => request.ClientId == 1 ? throw new SignInGoneException() : true;

        private static SignInRequest Create(ulong clientId) => new(
            clientId, 1, Browser, SignInPlatform.WebBrowser, "Hanoi", null, "VN", "203.0.113.7",
            FirstTime: true, OtherPlace: false, HighUsage: clientId == 102, Persistence: 1);
    }
}
