using SteamKit2;
using SteamKit2.Internal;

namespace BetterSteamAuth.Steam;

/// <summary>Measures Steam's clock through the account's own connection (ITwoFactorService/QueryTime).</summary>
public static class TimeSync
{
    private static readonly TimeSpan FirstRetry = TimeSpan.FromMinutes(1);

    public static async Task SyncAsync(AccountConnection connection, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(connection);
        cancellationToken.ThrowIfCancellationRequested();

        using var api = connection.WebApi("ITwoFactorService");
        var request = new CTwoFactor_Time_Request { sender_time = (ulong)DateTimeOffset.UtcNow.ToUnixTimeSeconds() };
        WebAPI.WebAPIResponse<CTwoFactor_Time_Response> response;
        try
        {
            response = await api.CallProtobufAsync<CTwoFactor_Time_Response, CTwoFactor_Time_Request>(
                HttpMethod.Post, "QueryTime", request).ConfigureAwait(false);
        }
        catch (WebAPIRequestException ex)
        {
            throw new SteamUnavailableException($"QueryTime failed: HTTP {(int)ex.StatusCode}", ex, ex.StatusCode);
        }

        if (response.Result is not (EResult.OK or EResult.Invalid) || response.Body.server_time == 0)
        {
            throw new SteamUnavailableException($"QueryTime failed: {response.Result}");
        }

        connection.Clock.Synchronize((long)response.Body.server_time);
    }

    /// <summary>
    /// Keeps the account's clock in sync: first after a random delay, then about every <paramref name="interval"/>
    /// with jitter, so accounts never sync in lockstep. A failure keeps the last known time and is tried again
    /// after a minute, then less and less often.
    /// </summary>
    public static async Task RunAsync(AccountConnection connection, TimeSpan interval, Action<Exception>? onError, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(connection);

        try
        {
            await Task.Delay(Jitter(TimeSpan.FromSeconds(10)), cancellationToken).ConfigureAwait(false);
            int failures = 0;
            while (true)
            {
                try
                {
                    await SyncAsync(connection, cancellationToken).ConfigureAwait(false);
                    failures = 0;
                }
                catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
                {
                    // Whatever it was, the loop goes on: codes depend on this clock.
                    onError?.Invoke(ex);
                    failures++;
                }

                var wait = failures == 0 ? interval : Backoff.After(failures - 1, FirstRetry, interval);
                await Task.Delay(wait + Jitter(wait / 10), cancellationToken).ConfigureAwait(false);
            }
        }
        catch (Exception) when (cancellationToken.IsCancellationRequested)
        {
            // Stopped: the app locked or closed.
        }
    }

    private static TimeSpan Jitter(TimeSpan max)
        => TimeSpan.FromMilliseconds(System.Security.Cryptography.RandomNumberGenerator.GetInt32((int)max.TotalMilliseconds));
}
