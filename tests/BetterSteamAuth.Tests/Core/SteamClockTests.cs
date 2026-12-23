using BetterSteamAuth.Core.Guard;

namespace BetterSteamAuth.Tests.Core;

public class SteamClockTests
{
    [Fact]
    public void Changing_this_computers_clock_after_a_sync_does_not_change_steam_time()
    {
        var time = new ManualTime();
        var clock = new SteamClock(time);
        Assert.False(clock.IsSynchronized);
        clock.Synchronize(1_800_000_000);

        time.ChangeWallClock(TimeSpan.FromMinutes(-7));
        time.Pass(TimeSpan.FromSeconds(42));

        Assert.True(clock.IsSynchronized);
        Assert.Equal(1_800_000_042, clock.Now);
    }
}
