using BetterSteamAuth.Core.Accounts;

namespace BetterSteamAuth.Steam;

/// <summary>How long to wait after failures.</summary>
public static class Backoff
{
    public static readonly TimeSpan Longest = TimeSpan.FromMinutes(15);

    /// <summary><paramref name="usual"/> doubled for each failure in a row, up to <paramref name="longest"/>.</summary>
    public static TimeSpan After(int failures, TimeSpan usual, TimeSpan? longest = null)
    {
        var limit = longest ?? Longest;
        double seconds = usual.TotalSeconds * Math.Pow(2, Math.Clamp(failures, 0, 30));
        return seconds >= limit.TotalSeconds ? limit : TimeSpan.FromSeconds(seconds);
    }
}

/// <summary>
/// Steam limits requests by address, so accounts that share a route (the direct connection, or the same proxy) pause
/// together when one of them is limited. Afterwards that route is used more slowly until the app restarts.
/// </summary>
public sealed class RouteLimits(TimeProvider timeProvider)
{
    public static readonly TimeSpan FirstPause = TimeSpan.FromMinutes(2);
    public static readonly TimeSpan LongestPause = TimeSpan.FromMinutes(30);

    /// <summary>How far apart checks start on a route that was limited before.</summary>
    public static readonly TimeSpan Spacing = TimeSpan.FromSeconds(10);

    /// <summary>A route left alone by Steam for this long starts again from the shortest pause.</summary>
    private static readonly TimeSpan Forgiven = TimeSpan.FromHours(1);

    private readonly Lock _lock = new();
    private readonly Dictionary<Route, State> _routes = [];

    public RouteLimits() : this(TimeProvider.System)
    {
    }

    /// <summary>Steam limited a request on this route. <paramref name="retryAfter"/> is used when it's longer than the pause.</summary>
    public void Report(ProxySettings? proxy, TimeSpan? retryAfter = null)
    {
        lock (_lock)
        {
            var now = timeProvider.GetUtcNow();
            if (!_routes.TryGetValue(new Route(proxy), out var state))
            {
                _routes[new Route(proxy)] = state = new State();
            }

            // Requests already under way when the pause began are limited too: that's still the same limit.
            if (now >= state.PausedUntil)
            {
                state.Pauses = now - state.PausedUntil > Forgiven ? 0 : state.Pauses;
                state.PausedUntil = now + Backoff.After(state.Pauses, FirstPause, LongestPause);
                state.Pauses++;
            }

            if (retryAfter is { } asked && now + asked > state.PausedUntil)
            {
                state.PausedUntil = now + asked;
            }
        }
    }

    /// <summary>When this route may be used again, or null when it isn't paused.</summary>
    public DateTimeOffset? PausedUntil(ProxySettings? proxy)
    {
        lock (_lock)
        {
            return _routes.TryGetValue(new Route(proxy), out var state) && state.PausedUntil > timeProvider.GetUtcNow()
                ? state.PausedUntil
                : null;
        }
    }

    /// <summary>Takes the next free start on this route and returns how long to wait for it: nothing, unless it was limited before.</summary>
    public TimeSpan TakeTurn(ProxySettings? proxy)
    {
        lock (_lock)
        {
            if (!_routes.TryGetValue(new Route(proxy), out var state))
            {
                return TimeSpan.Zero;
            }

            var now = timeProvider.GetUtcNow();
            var start = state.NextStart > now ? state.NextStart : now;
            state.NextStart = start + Spacing;
            return start - now;
        }
    }

    private readonly record struct Route(ProxySettings? Proxy);

    private sealed class State
    {
        public DateTimeOffset PausedUntil { get; set; }

        public DateTimeOffset NextStart { get; set; }

        public int Pauses { get; set; }
    }
}
