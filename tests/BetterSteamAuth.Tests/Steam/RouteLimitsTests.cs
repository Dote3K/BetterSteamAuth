using BetterSteamAuth.Core.Accounts;
using BetterSteamAuth.Steam;

namespace BetterSteamAuth.Tests.Steam;

public class RouteLimitsTests
{
    private static readonly ProxySettings Proxy = Parse("socks5://203.0.113.5:1080");
    private readonly ManualTime _time = new();
    private readonly RouteLimits _limits;

    public RouteLimitsTests() => _limits = new RouteLimits(_time);

    [Theory]
    [InlineData(0, 60)]
    [InlineData(1, 120)]
    [InlineData(3, 480)]
    [InlineData(4, 900)]
    [InlineData(1000, 900)]
    public void Waits_double_up_to_a_limit(int failures, int seconds)
        => Assert.Equal(TimeSpan.FromSeconds(seconds), Backoff.After(failures, TimeSpan.FromMinutes(1)));

    [Fact]
    public void Only_accounts_on_the_limited_route_pause()
    {
        _limits.Report(Proxy);

        Assert.Equal(_time.GetUtcNow() + RouteLimits.FirstPause, _limits.PausedUntil(Parse("socks5://203.0.113.5:1080")));
        Assert.Null(_limits.PausedUntil(null));
        Assert.Null(_limits.PausedUntil(Parse("socks5://203.0.113.6:1080")));
    }

    [Fact]
    public void Requests_limited_together_count_as_one_limit()
    {
        _limits.Report(null);
        _time.Pass(TimeSpan.FromSeconds(1));
        _limits.Report(null);
        _time.Pass(RouteLimits.FirstPause);

        Assert.Null(_limits.PausedUntil(null));
    }

    [Fact]
    public void Being_limited_again_pauses_longer_until_a_quiet_hour()
    {
        var pauses = new List<double>();
        for (int i = 0; i < 6; i++)
        {
            _limits.Report(null);
            var pause = _limits.PausedUntil(null)!.Value - _time.GetUtcNow();
            pauses.Add(pause.TotalMinutes);
            _time.Pass(pause);
        }

        Assert.Equal([2, 4, 8, 16, 30, 30], pauses);

        _time.Pass(TimeSpan.FromMinutes(61));
        _limits.Report(null);
        Assert.Equal(_time.GetUtcNow() + RouteLimits.FirstPause, _limits.PausedUntil(null));
    }

    [Fact]
    public void A_longer_wait_asked_for_by_steam_wins()
    {
        _limits.Report(null, TimeSpan.FromMinutes(10));
        Assert.Equal(_time.GetUtcNow() + TimeSpan.FromMinutes(10), _limits.PausedUntil(null));

        _limits.Report(Proxy, TimeSpan.FromSeconds(5));
        Assert.Equal(_time.GetUtcNow() + RouteLimits.FirstPause, _limits.PausedUntil(Proxy));
    }

    [Fact]
    public void Checks_are_spaced_only_on_a_route_that_was_limited()
    {
        Assert.Equal(TimeSpan.Zero, _limits.TakeTurn(null));
        Assert.Equal(TimeSpan.Zero, _limits.TakeTurn(null));

        _limits.Report(null);
        _time.Pass(RouteLimits.FirstPause);
        Assert.Equal(TimeSpan.Zero, _limits.TakeTurn(null));
        Assert.Equal(RouteLimits.Spacing, _limits.TakeTurn(null));
        Assert.Equal(2 * RouteLimits.Spacing, _limits.TakeTurn(null));
        Assert.Equal(TimeSpan.Zero, _limits.TakeTurn(Proxy));
    }

    private static ProxySettings Parse(string line) => ProxyParser.TryParse(line, out var proxy) ? proxy! : throw new FormatException(line);
}
