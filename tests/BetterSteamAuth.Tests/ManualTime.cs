namespace BetterSteamAuth.Tests;

/// <summary>A clock tests move by hand: the wall clock can be changed without time passing.</summary>
internal sealed class ManualTime : TimeProvider
{
    private DateTimeOffset _wall = DateTimeOffset.FromUnixTimeSeconds(1_763_030_400);
    private long _elapsed;

    public override long TimestampFrequency => TimeSpan.TicksPerSecond;

    public override DateTimeOffset GetUtcNow() => _wall;

    public override long GetTimestamp() => _elapsed;

    public void Pass(TimeSpan time)
    {
        _wall += time;
        _elapsed += time.Ticks;
    }

    public void ChangeWallClock(TimeSpan by) => _wall += by;
}
