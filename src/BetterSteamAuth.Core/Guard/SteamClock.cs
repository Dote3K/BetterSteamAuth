namespace BetterSteamAuth.Core.Guard;

/// <summary>
/// Steam time as seen by one account: the server's time at that account's last sync plus the time that has passed
/// since, so changing this computer's clock afterwards doesn't change it. Each account owns its own clock.
/// </summary>
public sealed class SteamClock(TimeProvider timeProvider)
{
    private Sync? _sync;

    public SteamClock() : this(TimeProvider.System)
    {
    }

    /// <summary>Whether Steam's time is known. Until then <see cref="Now"/> is this computer's clock.</summary>
    public bool IsSynchronized => Volatile.Read(ref _sync) is not null;

    /// <summary>Current Steam time in Unix seconds.</summary>
    public long Now => Volatile.Read(ref _sync) is { } sync
        ? sync.ServerTime + (long)timeProvider.GetElapsedTime(sync.Timestamp).TotalSeconds
        : timeProvider.GetUtcNow().ToUnixTimeSeconds();

    /// <summary>Records a sync result: the server's Unix time at the moment of the response.</summary>
    public void Synchronize(long serverTime) => Volatile.Write(ref _sync, new Sync(serverTime, timeProvider.GetTimestamp()));

    private sealed record Sync(long ServerTime, long Timestamp);
}
