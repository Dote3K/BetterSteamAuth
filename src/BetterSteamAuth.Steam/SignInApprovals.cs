using System.Buffers.Binary;
using System.Net;
using System.Security.Cryptography;
using System.Text.RegularExpressions;
using SteamKit2;
using SteamKit2.Internal;

namespace BetterSteamAuth.Steam;

/// <summary>What is asking to sign in, as Steam reports it.</summary>
public enum SignInPlatform
{
    Unknown,
    SteamClient,
    WebBrowser,
    MobileApp,
}

/// <summary>A sign-in waiting for this account's authenticator. Device and place come from Steam and the other device.</summary>
/// <param name="Device">The name the other device gave itself; web pages send the browser's user agent.</param>
/// <param name="FirstTime">Steam hasn't seen this account sign in from there before.</param>
/// <param name="OtherPlace">It comes from a different place than the connection that asked for these details.</param>
/// <param name="HighUsage">Steam sees unusually many sign-ins like this one.</param>
/// <param name="Persistence">How long the other device asked to stay signed in; sent back unchanged.</param>
public sealed record SignInRequest(
    ulong ClientId, int Version, string Device, SignInPlatform Platform, string? City, string? State, string? Country,
    string? IpAddress, bool FirstTime, bool OtherPlace, bool HighUsage, int Persistence);

/// <summary>Steam no longer lists this sign-in: it expired or was answered somewhere else.</summary>
public sealed class SignInGoneException : Exception
{
    public SignInGoneException() : base("The sign-in is no longer waiting.")
    {
    }

    public SignInGoneException(string message) : base(message)
    {
    }

    public SignInGoneException(string message, Exception innerException) : base(message, innerException)
    {
    }
}

/// <summary>
/// Approves or denies sign-ins the way the Steam mobile app does: IAuthenticationService through the account's own
/// connection, with its access token and a signature made with the shared secret.
/// </summary>
public static partial class SignInApprovals
{
    private const string Service = "IAuthenticationService";

    /// <summary>The sign-ins waiting for this account. Ones that expire while they are being read are left out.</summary>
    public static async Task<IReadOnlyList<SignInRequest>> ListAsync(
        AccountConnection connection, string accessToken, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(connection);
        var response = await Call<CAuthentication_GetAuthSessionsForAccount_Response, CAuthentication_GetAuthSessionsForAccount_Request>(
            connection, accessToken, HttpMethod.Get, "GetAuthSessionsForAccount", new(), cancellationToken).ConfigureAwait(false);

        var requests = new List<SignInRequest>();
        foreach (ulong clientId in response.client_ids)
        {
            try
            {
                requests.Add(await GetAsync(connection, accessToken, clientId, cancellationToken: cancellationToken).ConfigureAwait(false));
            }
            catch (SignInGoneException)
            {
                // Answered or expired in between.
            }
        }

        return requests;
    }

    /// <param name="version">The version from a QR code; otherwise the one Steam reports is used.</param>
    /// <exception cref="SignInGoneException">It expired or was already answered.</exception>
    public static async Task<SignInRequest> GetAsync(
        AccountConnection connection, string accessToken, ulong clientId, int? version = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(connection);
        var info = await Call<CAuthentication_GetAuthSessionInfo_Response, CAuthentication_GetAuthSessionInfo_Request>(
            connection, accessToken, HttpMethod.Post, "GetAuthSessionInfo", new() { client_id = clientId }, cancellationToken).ConfigureAwait(false);

        return new SignInRequest(
            clientId,
            version ?? info.version,
            info.device_friendly_name,
            info.platform_type switch
            {
                EAuthTokenPlatformType.k_EAuthTokenPlatformType_SteamClient => SignInPlatform.SteamClient,
                EAuthTokenPlatformType.k_EAuthTokenPlatformType_WebBrowser => SignInPlatform.WebBrowser,
                EAuthTokenPlatformType.k_EAuthTokenPlatformType_MobileApp => SignInPlatform.MobileApp,
                _ => SignInPlatform.Unknown,
            },
            NullIfEmpty(info.city),
            NullIfEmpty(info.state),
            NullIfEmpty(info.country),
            NullIfEmpty(info.ip),
            info.login_history == EAuthSessionSecurityHistory.k_EAuthSessionSecurityHistory_NoPriorHistory,
            info.requestor_location_mismatch,
            info.high_usage_login,
            (int)info.requested_persistence);
    }

    /// <exception cref="SignInGoneException">It expired or was already answered.</exception>
    public static async Task RespondAsync(
        AccountConnection connection, string accessToken, string sharedSecret, SignInRequest request, bool approve,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(connection);
        ArgumentNullException.ThrowIfNull(request);
        await Call<CAuthentication_UpdateAuthSessionWithMobileConfirmation_Response, CAuthentication_UpdateAuthSessionWithMobileConfirmation_Request>(
            connection, accessToken, HttpMethod.Post, "UpdateAuthSessionWithMobileConfirmation", new()
            {
                version = request.Version,
                client_id = request.ClientId,
                steamid = connection.SteamId,
                signature = Sign(sharedSecret, request.Version, request.ClientId, connection.SteamId),
                confirm = approve,
                persistence = (ESessionPersistence)request.Persistence,
            },
            cancellationToken).ConfigureAwait(false);
    }

    /// <summary>HMAC-SHA256 with the shared secret over version (2 bytes), client ID (8) and SteamID (8), little-endian.</summary>
    internal static byte[] Sign(string sharedSecret, int version, ulong clientId, ulong steamId)
    {
        Span<byte> data = stackalloc byte[18];
        BinaryPrimitives.WriteUInt16LittleEndian(data, checked((ushort)version));
        BinaryPrimitives.WriteUInt64LittleEndian(data[2..], clientId);
        BinaryPrimitives.WriteUInt64LittleEndian(data[10..], steamId);
        byte[] key = Convert.FromBase64String(sharedSecret);
        try
        {
            return HMACSHA256.HashData(key, data);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(key);
        }
    }

    /// <summary>
    /// The browser and system in a user agent ("Chrome", "Windows"), or null when <paramref name="device"/> isn't one.
    /// Either part is null when it isn't recognized.
    /// </summary>
    public static (string? Browser, string? System)? ReadUserAgent(string device)
    {
        ArgumentNullException.ThrowIfNull(device);
        if (!device.StartsWith("Mozilla/", StringComparison.Ordinal))
        {
            return null;
        }

        // Order matters: most browsers also claim to be Chrome and Safari, and Android claims to be Linux.
        return (
            First(device, ("Valve Steam", "Steam"), ("Edg", "Edge"), ("OPR/", "Opera"), ("Firefox/", "Firefox"), ("FxiOS/", "Firefox"),
                ("CriOS/", "Chrome"), ("Chrome/", "Chrome"), ("Safari/", "Safari")),
            First(device, ("Windows", "Windows"), ("Android", "Android"), ("iPhone", "iPhone"), ("iPad", "iPad"), ("Macintosh", "macOS"),
                ("CrOS", "ChromeOS"), ("Linux", "Linux")));
    }

    /// <summary>The sign-in in a Steam QR code's text (<c>https://s.team/q/1/123</c>), or null for anything else.</summary>
    public static (int Version, ulong ClientId)? ReadQrText(string? text)
        => text is not null && QrText().Match(text) is { Success: true } match
           && ushort.TryParse(match.Groups[1].ValueSpan, out ushort version) && ulong.TryParse(match.Groups[2].ValueSpan, out ulong clientId)
            ? (version, clientId)
            : null;

    [GeneratedRegex(@"\Ahttps?://s\.team/q/([0-9]+)/([0-9]+)(\?.*)?\z", RegexOptions.CultureInvariant)]
    private static partial Regex QrText();

    private static string? First(string text, params ReadOnlySpan<(string Token, string Name)> known)
    {
        foreach (var (token, name) in known)
        {
            if (text.Contains(token, StringComparison.Ordinal))
            {
                return name;
            }
        }

        return null;
    }

    private static string? NullIfEmpty(string? value) => string.IsNullOrWhiteSpace(value) ? null : value;

    private static async Task<TResponse> Call<TResponse, TRequest>(
        AccountConnection connection, string accessToken, HttpMethod method, string func, TRequest request, CancellationToken cancellationToken)
        where TResponse : ProtoBuf.IExtensible, new()
        where TRequest : ProtoBuf.IExtensible, new()
    {
        cancellationToken.ThrowIfCancellationRequested();
        using var api = connection.WebApi(Service);
        WebAPI.WebAPIResponse<TResponse> response;
        try
        {
            response = await api.CallProtobufAsync<TResponse, TRequest>(
                method, func, request, extraArgs: new Dictionary<string, object?> { ["access_token"] = accessToken }).ConfigureAwait(false);
        }
        catch (WebAPIRequestException ex) when (ex.StatusCode is HttpStatusCode.Unauthorized)
        {
            throw new SessionExpiredException("Steam rejected the access token.", ex);
        }
        catch (WebAPIRequestException ex)
        {
            throw new HttpRequestException($"{func} failed: HTTP {(int)ex.StatusCode}", ex, ex.StatusCode);
        }

        return response.Result switch
        {
            EResult.OK => response.Body,
            EResult.FileNotFound or EResult.Expired or EResult.DuplicateRequest or EResult.NoMatch
                => throw new SignInGoneException($"{func} failed: {response.Result}"),
            _ => throw new LoginFailedException(response.Result, $"{func} failed: {response.Result}"),
        };
    }
}
