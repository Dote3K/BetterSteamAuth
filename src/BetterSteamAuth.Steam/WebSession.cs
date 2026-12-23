using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text.Json;
using BetterSteamAuth.Core.Accounts;
using SteamKit2;

namespace BetterSteamAuth.Steam;

/// <summary>Thrown when the account's tokens no longer work and the user must sign in again.</summary>
public sealed class SessionExpiredException : Exception
{
    public SessionExpiredException() : base("The Steam session has expired.")
    {
    }

    public SessionExpiredException(string message) : base(message)
    {
    }

    public SessionExpiredException(string message, Exception innerException) : base(message, innerException)
    {
    }
}

/// <summary>
/// Keeps an account's web session usable: refreshes the access token from the refresh token
/// before it expires and puts the session cookies on the account's own cookie jar.
/// </summary>
public static class WebSession
{
    private static readonly TimeSpan RefreshMargin = TimeSpan.FromMinutes(5);
    private static readonly string[] CookieDomains = ["steamcommunity.com", "store.steampowered.com"];

    public static string NewSessionId() => Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16));

    /// <summary>Expiry from a Steam JWT's <c>exp</c> claim, or null if it can't be read.</summary>
    public static DateTimeOffset? GetExpiry(string? jwt)
    {
        string[]? parts = jwt?.Split('.');
        if (parts is not { Length: 3 })
        {
            return null;
        }

        try
        {
            string base64 = parts[1].Replace('-', '+').Replace('_', '/');
            base64 = base64.PadRight(base64.Length + ((4 - (base64.Length % 4)) % 4), '=');
            using var doc = JsonDocument.Parse(Convert.FromBase64String(base64));
            return doc.RootElement.TryGetProperty("exp", out var exp) && exp.TryGetInt64(out long seconds)
                ? DateTimeOffset.FromUnixTimeSeconds(seconds)
                : null;
        }
        catch (Exception ex) when (ex is FormatException or JsonException)
        {
            return null;
        }
    }

    /// <summary>
    /// Makes sure <paramref name="session"/> has a valid access token (refreshing it if needed) and
    /// applies the session cookies. Returns true when the session changed and must be saved.
    /// Throws <see cref="SessionExpiredException"/> when the user has to sign in again; a temporary failure
    /// stays an <see cref="HttpRequestException"/>.
    /// </summary>
    public static Task<bool> EnsureAsync(AccountConnection connection, MaFileSession? session, CancellationToken cancellationToken = default)
        => PrepareAsync(connection, session, renew: false, cancellationToken);

    /// <summary>Like <see cref="EnsureAsync"/>, with a new access token even if this one looks valid, because Steam didn't take it.</summary>
    public static Task<bool> RenewAsync(AccountConnection connection, MaFileSession? session, CancellationToken cancellationToken = default)
        => PrepareAsync(connection, session, renew: true, cancellationToken);

    private static async Task<bool> PrepareAsync(AccountConnection connection, MaFileSession? session, bool renew, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(connection);
        if (session is null || string.IsNullOrEmpty(session.RefreshToken))
        {
            throw new SessionExpiredException();
        }

        // This computer's clock may be wrong: ask Steam for the time before calling a token expired.
        if (!connection.Clock.IsSynchronized && IsExpired(session.RefreshToken, connection, TimeSpan.Zero))
        {
            await TimeSync.SyncAsync(connection, cancellationToken).ConfigureAwait(false);
        }

        if (IsExpired(session.RefreshToken, connection, TimeSpan.Zero))
        {
            throw new SessionExpiredException();
        }

        bool changed = false;
        if (string.IsNullOrEmpty(session.SessionId))
        {
            session.SessionId = NewSessionId();
            changed = true;
        }

        if (renew || string.IsNullOrEmpty(session.AccessToken) || IsExpired(session.AccessToken, connection, RefreshMargin))
        {
            try
            {
                var (access, refresh) = await SteamLogin.RefreshAccessTokenAsync(connection, session.RefreshToken, cancellationToken)
                    .ConfigureAwait(false);
                session.AccessToken = access;
                session.RefreshToken = refresh ?? session.RefreshToken;
                changed = true;
            }
            catch (LoginFailedException ex) when (ex.Result is EResult.RateLimitExceeded or EResult.AccountLoginDeniedThrottle)
            {
                connection.ReportLimited();
                throw new RateLimitedException("Steam is limiting session renewals.", ex);
            }
            catch (LoginFailedException ex) when (IsTemporary(ex.Result))
            {
                throw new SteamUnavailableException(ex.Message, ex);
            }
            catch (LoginFailedException ex)
            {
                throw new SessionExpiredException("Steam rejected the refresh token.", ex);
            }
        }

        ApplyCookies(connection, session);
        return changed;
    }

    /// <summary>Results that say Steam couldn't answer, rather than that the refresh token is no good.</summary>
    private static bool IsTemporary(EResult result)
        => result is EResult.Invalid or EResult.Fail or EResult.NoConnection or EResult.Busy or EResult.Timeout or EResult.Pending
            or EResult.ServiceUnavailable or EResult.TryAnotherCM or EResult.RemoteCallFailed or EResult.RemoteDisconnect
            or EResult.IOFailure or EResult.UnexpectedError or EResult.ServiceReadOnly or EResult.ConnectFailed;

    private static bool IsExpired(string token, AccountConnection connection, TimeSpan margin)
        => GetExpiry(token) is { } expiry && (expiry - margin).ToUnixTimeSeconds() <= connection.Clock.Now;

    private static void ApplyCookies(AccountConnection connection, MaFileSession session)
    {
        string steamLoginSecure = string.Create(
            CultureInfo.InvariantCulture, $"{connection.SteamId}%7C%7C{session.AccessToken}");
        foreach (string domain in CookieDomains)
        {
            connection.Cookies.Add(new Cookie("steamLoginSecure", steamLoginSecure, "/", domain) { Secure = true, HttpOnly = true });
            connection.Cookies.Add(new Cookie("sessionid", session.SessionId, "/", domain));
            connection.Cookies.Add(new Cookie("mobileClient", "android", "/", domain));
            connection.Cookies.Add(new Cookie("mobileClientVersion", MobileClient.ClientVersionCookie, "/", domain));
            connection.Cookies.Add(new Cookie("Steam_Language", "english", "/", domain));
        }
    }
}
