using BetterSteamAuth.Core.Accounts;

namespace BetterSteamAuth.Steam;

/// <summary>What became of one confirmation that was accepted or rejected.</summary>
public enum AnswerResult
{
    /// <summary>Steam took it.</summary>
    Done,

    /// <summary>Steam didn't take it: it's still waiting and can be tried again.</summary>
    NotTaken,

    /// <summary>Steam's reply was lost, but it left the list, so it most likely went through.</summary>
    LostButGone,

    /// <summary>Steam's reply was lost, and so was the list afterwards.</summary>
    Lost,
}

/// <param name="SignedOut">Nothing was sent because the account has to sign in again.</param>
public sealed record AnswerReport(IReadOnlyDictionary<ulong, AnswerResult> Results, bool SignedOut = false)
{
    internal static AnswerReport All(IEnumerable<MobileConfirmation> confirmations, AnswerResult result, bool signedOut = false)
        => new(confirmations.ToDictionary(c => c.Id, _ => result), signedOut);
}

/// <summary>
/// Loading and answering an account's confirmations, including keeping its session usable. Runs on the caller's
/// context, where <c>save</c> is called when the session changed.
/// </summary>
public static class AccountConfirmations
{
    public static async Task<IReadOnlyList<MobileConfirmation>> GetAsync(
        AccountConnection connection, MaFile maFile, Action<MaFile> save, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(connection);
        ArgumentNullException.ThrowIfNull(maFile);
        ArgumentNullException.ThrowIfNull(save);
        if (await WebSession.EnsureAsync(connection, maFile.Session, cancellationToken).ConfigureAwait(true))
        {
            save(maFile);
        }

        try
        {
            return await ListAsync().ConfigureAwait(true);
        }
        catch (Exception ex) when (ex is SessionExpiredException or SteamUnavailableException { StatusCode: null })
        {
            // Steam turned the request down. The access token or the signature's time may be the reason, so renew
            // both once before calling it anything else.
            await TimeSync.SyncAsync(connection, cancellationToken).ConfigureAwait(true);
            if (await WebSession.RenewAsync(connection, maFile.Session, cancellationToken).ConfigureAwait(true))
            {
                save(maFile);
            }

            return await ListAsync().ConfigureAwait(true);
        }

        Task<IReadOnlyList<MobileConfirmation>> ListAsync()
            => Confirmations.GetAsync(connection, maFile.IdentitySecret!, maFile.DeviceId!, cancellationToken);
    }

    /// <summary>
    /// Accepts or rejects confirmations. Never sends twice when Steam may already have acted: a lost reply is
    /// settled by looking at the list once.
    /// </summary>
    public static async Task<AnswerReport> AnswerAsync(
        AccountConnection connection, MaFile maFile, Action<MaFile> save, IReadOnlyCollection<MobileConfirmation> confirmations, bool accept)
    {
        ArgumentNullException.ThrowIfNull(connection);
        ArgumentNullException.ThrowIfNull(maFile);
        ArgumentNullException.ThrowIfNull(save);
        ArgumentNullException.ThrowIfNull(confirmations);

        bool sent = false;
        try
        {
            if (await WebSession.EnsureAsync(connection, maFile.Session).ConfigureAwait(true))
            {
                save(maFile);
            }

            bool ok;
            try
            {
                ok = await SendAsync().ConfigureAwait(true);
            }
            catch (SessionExpiredException)
            {
                // Refused before anything was done with it, so sending again is safe.
                sent = false;
                if (await WebSession.RenewAsync(connection, maFile.Session).ConfigureAwait(true))
                {
                    save(maFile);
                }

                ok = await SendAsync().ConfigureAwait(true);
            }

            return AnswerReport.All(confirmations, ok ? AnswerResult.Done : AnswerResult.NotTaken);
        }
        catch (SessionExpiredException)
        {
            return AnswerReport.All(confirmations, AnswerResult.NotTaken, signedOut: true);
        }
        catch (Exception ex) when (SteamFailure.KindOf(ex) != FailureKind.Unexpected)
        {
            if (!sent || ex is RateLimitedException || NeverLeft(ex))
            {
                return AnswerReport.All(confirmations, AnswerResult.NotTaken);
            }
        }

        try
        {
            var waiting = (await GetAsync(connection, maFile, save).ConfigureAwait(true)).Select(c => c.Id).ToHashSet();
            return new AnswerReport(confirmations.ToDictionary(
                c => c.Id, c => waiting.Contains(c.Id) ? AnswerResult.NotTaken : AnswerResult.LostButGone));
        }
        catch (Exception ex) when (SteamFailure.KindOf(ex) != FailureKind.Unexpected)
        {
            return AnswerReport.All(confirmations, AnswerResult.Lost);
        }

        Task<bool> SendAsync()
        {
            sent = true;
            return Confirmations.RespondAsync(connection, maFile.IdentitySecret!, maFile.DeviceId!, confirmations, accept);
        }
    }

    /// <summary>The connection was never made, so the request can't have reached Steam.</summary>
    private static bool NeverLeft(Exception ex) => ex is HttpRequestException
    {
        HttpRequestError: HttpRequestError.NameResolutionError or HttpRequestError.ConnectionError
            or HttpRequestError.SecureConnectionError or HttpRequestError.ProxyTunnelError,
    };
}
