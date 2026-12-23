using System.Net;
using BetterSteamAuth.Core.Accounts;
using BetterSteamAuth.Core.Guard;
using BetterSteamAuth.Steam.Network;
using SteamKit2;

namespace BetterSteamAuth.Steam;

/// <summary>
/// Everything one account uses to talk to Steam. Nothing here is shared between accounts:
/// its own connection pool, cookies, proxy, clock and SteamKit2 configuration.
/// </summary>
public sealed class AccountConnection : IDisposable
{
    /// <summary>Longer than any answer Steam means to give; HttpClient would wait 100 seconds.</summary>
    private static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(20);

    private readonly HttpMessageHandler _handler;
    private readonly RouteLimits? _limits;

    /// <param name="limits">Told when Steam limits a request on this connection.</param>
    public AccountConnection(ulong steamId, ProxySettings? proxy, NetworkPolicy network, RouteLimits? limits = null)
        : this(steamId, proxy, cookies => CreateHandler(proxy, network, cookies), limits)
    {
    }

    /// <summary>For tests: requests go to <paramref name="transport"/> instead of the network.</summary>
    internal AccountConnection(ulong steamId, ProxySettings? proxy, Func<CookieContainer, HttpMessageHandler> transport, RouteLimits? limits)
    {
        SteamId = steamId;
        Proxy = proxy;
        _limits = limits;
        _handler = new RateLimitHandler(this) { InnerHandler = transport(Cookies) };

        // SteamKit2 disposes the HttpClient it gets after each interface, so hand out
        // fresh clients that share (and never dispose) this account's handler.
        Configuration = SteamConfiguration.Create(builder => builder.WithHttpClientFactory(_ => CreateHttpClient()));
    }

    private static SniRetryHandler CreateHandler(ProxySettings? proxy, NetworkPolicy network, CookieContainer cookies)
    {
        ArgumentNullException.ThrowIfNull(network);
        var sockets = new SocketsHttpHandler
        {
            ConnectCallback = network.ConnectAsync,
            // Proxy assigned: always use it, never fall back to a direct connection (fail-closed).
            // No proxy: connect directly and ignore any system-wide proxy.
            UseProxy = proxy is not null,
            Proxy = proxy is null ? null : CreateProxy(proxy),
            UseCookies = true,
            CookieContainer = cookies,
            AutomaticDecompression = DecompressionMethods.All,
            PooledConnectionLifetime = TimeSpan.FromMinutes(5),
        };
        return new SniRetryHandler(network) { InnerHandler = sockets };
    }

    public ulong SteamId { get; }

    public ProxySettings? Proxy { get; }

    /// <summary>The same for every account, as the real app sends it.</summary>
    public static string UserAgent => MobileClient.UserAgent;

    public CookieContainer Cookies { get; } = new();

    public SteamClock Clock { get; } = new();

    public SteamConfiguration Configuration { get; }

    /// <summary>A client on this account's connection, for non-WebAPI requests (community pages).</summary>
    public HttpClient CreateHttpClient()
    {
        var client = new HttpClient(_handler, disposeHandler: false) { Timeout = RequestTimeout };
        client.DefaultRequestHeaders.UserAgent.ParseAdd(UserAgent);
        return client;
    }

    public WebAPI.AsyncInterface WebApi(string iface) => Configuration.GetAsyncWebAPIInterface(iface);

    /// <summary>Steam limited this account's route: every account on it should slow down.</summary>
    internal void ReportLimited(TimeSpan? retryAfter = null) => _limits?.Report(Proxy, retryAfter);

    public void Dispose() => _handler.Dispose();

    /// <summary>Turns HTTP 429 into <see cref="RateLimitedException"/>, whichever API was called.</summary>
    private sealed class RateLimitHandler(AccountConnection connection) : DelegatingHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var response = await base.SendAsync(request, cancellationToken).ConfigureAwait(false);
            if (response.StatusCode != HttpStatusCode.TooManyRequests)
            {
                return response;
            }

            var retryAfter = response.Headers.RetryAfter;
            response.Dispose();
            if (IsSteam(request.RequestUri))
            {
                connection.ReportLimited(retryAfter?.Delta ?? (retryAfter?.Date - DateTimeOffset.UtcNow));
            }

            throw new RateLimitedException();
        }

        /// <summary>Not the servers pictures come from, whose limits say nothing about confirmations.</summary>
        private static bool IsSteam(Uri? uri) => uri?.Host is "steamcommunity.com" or "api.steampowered.com";
    }

    private static WebProxy CreateProxy(ProxySettings proxy) => new(proxy.Uri)
    {
        BypassProxyOnLocal = false,
        Credentials = proxy.Username is null ? null : new NetworkCredential(proxy.Username, proxy.Password),
    };
}
