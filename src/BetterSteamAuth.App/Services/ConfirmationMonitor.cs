using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using BetterSteamAuth.App.Resources;
using BetterSteamAuth.App.ViewModels;
using BetterSteamAuth.Steam;
using BetterSteamAuth.Storage;

namespace BetterSteamAuth.App.Services;

/// <summary>
/// What is known about one account's confirmations. <see cref="Problem"/> is set when checks fail, with the reason in
/// <see cref="Kind"/> when it was Steam or the network; the confirmations are then the last ones that loaded.
/// </summary>
public sealed record AccountCheck(
    ulong SteamId, IReadOnlyList<MobileConfirmation> Confirmations, string? Problem = null, bool ProblemNeedsLogin = false, FailureKind? Kind = null);

/// <summary>An account that accepts automatically hasn't loaded its confirmations for a while.</summary>
public sealed record AutoAcceptStoppedEvent(ulong SteamId, string AccountName, string Reason);

/// <summary>Confirmations of one account that just appeared, or that automation just sent.</summary>
public sealed record ConfirmationEvent(ulong SteamId, string AccountName, IReadOnlyList<MobileConfirmation> Confirmations, bool Ok);

/// <summary>
/// Checks every account for confirmations while the app is unlocked, whichever page is open: one loop per account on
/// its own jittered schedule and connection. Accepts what an account's automation allows and logs it, and tells
/// pages and notifications what changed. Failures make an account wait longer and longer, and accounts on a route
/// Steam is limiting wait together. Runs on the UI thread's context, so events arrive on the UI thread.
/// </summary>
public sealed class ConfirmationMonitor(ShellViewModel shell) : IDisposable
{
    /// <summary>A confirmation automation couldn't send is tried this many times, then left for a person.</summary>
    private const int MaxAutoAttempts = 2;

    /// <summary>One failed background check says nothing; from the second in a row it does.</summary>
    private const int FailuresBeforeSaying = 2;

    private static readonly TimeSpan SpreadOut = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan AutoAcceptPatience = TimeSpan.FromMinutes(30);
    private static readonly CompositeFormat NextTryFormat = CompositeFormat.Parse(Strings.ProblemNextTryFormat);

    private readonly Dictionary<ulong, AccountCheck> _latest = [];
    private readonly Dictionary<ulong, Schedule> _schedules = [];
    private readonly Dictionary<ulong, HashSet<ulong>> _known = [];
    private readonly Dictionary<ulong, int> _autoAttempts = [];
    private readonly Dictionary<ulong, Task> _inFlight = [];
    private readonly Dictionary<ulong, CancellationTokenSource> _loops = [];
    private IReadOnlyDictionary<ulong, AccountAutomation> _automation = new Dictionary<ulong, AccountAutomation>();
    private TaskCompletionSource _changed = NewSignal();
    private CancellationTokenSource _run = new();
    private bool _onScreen;
#if DEBUG
    private readonly HashSet<(ulong SteamId, ulong Id)> _sampleGone = [];
#endif

    /// <summary>After every check of an account, successful or not.</summary>
    public event EventHandler<AccountCheck>? Checked;

    /// <summary>Confirmations not seen before. Those already there at the first check after unlock aren't reported.</summary>
    public event EventHandler<ConfirmationEvent>? NewConfirmations;

    /// <summary>Confirmations automation sent, with whether Steam took them.</summary>
    public event EventHandler<ConfirmationEvent>? AutoAccepted;

    /// <summary>Automatic accepting has stood still for half an hour. Once, until it works again.</summary>
    public event EventHandler<AutoAcceptStoppedEvent>? AutoAcceptStopped;

    /// <summary>True while confirmations are on screen (the main window or the tray flyout).</summary>
    public bool OnScreen
    {
        get => _onScreen;
        set
        {
            if (_onScreen != value)
            {
                _onScreen = value;
                Wake();
            }
        }
    }

    public AccountCheck? Latest(ulong steamId) => _latest.GetValueOrDefault(steamId);

    public AccountAutomation AutomationFor(ulong steamId) => _automation.GetValueOrDefault(steamId) ?? AccountAutomation.Default;

    /// <summary>Whether the account is checked even when its confirmations aren't on screen, which auto-accept needs.</summary>
    public bool ChecksInBackground(AccountAutomation automation)
    {
        ArgumentNullException.ThrowIfNull(automation);
        return automation.Checks == ConfirmationChecks.Always
               || (automation.Checks == ConfirmationChecks.LikeSettings && shell.CheckInBackground);
    }

    /// <summary>Starts loops for accounts that have none, stops those of removed accounts, and rereads automation.</summary>
    public void Sync()
    {
        if (shell.Vault is not { IsUnlocked: true } vault)
        {
            return;
        }

        _automation = vault.ListAutomation();
        foreach (ulong steamId in _automation.Keys.Where(id => !_loops.ContainsKey(id)))
        {
            var loop = CancellationTokenSource.CreateLinkedTokenSource(_run.Token);
            _loops[steamId] = loop;
            _ = RunAsync(steamId, loop.Token);
        }

        foreach (ulong steamId in _loops.Keys.Where(id => !_automation.ContainsKey(id)).ToList())
        {
            _loops[steamId].Cancel();
            _loops[steamId].Dispose();
            _loops.Remove(steamId);
            _latest.Remove(steamId);
            _known.Remove(steamId);
            _schedules.Remove(steamId);
        }

        Wake();
    }

    /// <summary>Stops every loop and forgets every result (the app is locking).</summary>
    public void Stop()
    {
        _run.Cancel();
        _run.Dispose();
        _run = new CancellationTokenSource();
        foreach (var loop in _loops.Values)
        {
            loop.Dispose();
        }

        _loops.Clear();
        _latest.Clear();
        _known.Clear();
        _schedules.Clear();
        _autoAttempts.Clear();
        _inFlight.Clear();
        Wake();
    }

    /// <summary>Something that decides whether accounts are checked has changed: loops look again.</summary>
    public void Wake()
    {
        var previous = _changed;
        _changed = NewSignal();
        previous.TrySetResult();
    }

    /// <summary>
    /// Checks one account now, whatever its schedule (Refresh), and says so if it fails. Joins a check already
    /// running. While Steam is limiting this account's route, only says when the next try is.
    /// </summary>
    public Task CheckNowAsync(ulong steamId)
    {
        if (!_loops.ContainsKey(steamId))
        {
            return Task.CompletedTask;
        }

        var schedule = ScheduleOf(steamId);
        if (shell.RouteLimits.PausedUntil(shell.ConnectionFor(steamId).Proxy) is not null)
        {
            schedule.LastKind = FailureKind.Limited;
            Publish(Failed(steamId, FailureKind.Limited));
            return Task.CompletedTask;
        }

        schedule.AskedByUser = true;
        return CheckAsync(steamId, _run.Token);
    }

    public Task CheckAllNowAsync() => Task.WhenAll(_loops.Keys.ToList().Select(async steamId =>
    {
        try
        {
            await Task.Delay(shell.RouteLimits.TakeTurn(shell.ConnectionFor(steamId).Proxy), _run.Token).ConfigureAwait(true);
            await CheckNowAsync(steamId).ConfigureAwait(true);
        }
        catch (OperationCanceledException)
        {
            // Locked or closed.
        }
    }));

    /// <summary>What kept this account from loading may be fixed (signed in again, another proxy): check it soon.</summary>
    public void Retry(ulong steamId) => RetryWhere(id => id == steamId, TimeSpan.Zero);

    /// <summary>The computer slept: that time doesn't count as failing, and the network may be back.</summary>
    public void WokeUp()
    {
        foreach (var schedule in _schedules.Values.Where(s => s.FailingSince is not null))
        {
            schedule.FailingSince = DateTime.UtcNow;
        }

        RetryUnreachable();
    }

    /// <summary>The network is back: accounts that couldn't reach Steam try again, a little apart.</summary>
    public void RetryUnreachable() => RetryWhere(id => ScheduleOf(id).LastKind == FailureKind.Unreachable, SpreadOut);

    /// <summary>Proxies were checked: accounts waiting for theirs go on if it works again.</summary>
    public void ProxiesChecked()
    {
        if (_schedules.Values.Any(s => s.ProxyDown))
        {
            RetryWhere(id => ScheduleOf(id).ProxyDown && !IsProxyDead(id), SpreadOut);
        }
    }

    private void RetryWhere(Func<ulong, bool> applies, TimeSpan spread)
    {
        bool any = false;
        foreach (ulong steamId in _loops.Keys.Where(applies).ToList())
        {
            var schedule = ScheduleOf(steamId);
            schedule.Failures = 0;
            schedule.FailingSince = null;
            schedule.ProxyDown = false;
            schedule.Due = DateTime.UtcNow + Jitter(spread);
            any = true;
        }

        if (any)
        {
            Wake();
        }
    }

    /// <summary>Answered confirmations leave the latest list, so nothing shows them until the next check.</summary>
    public void Forget(ulong steamId, IReadOnlyCollection<ulong> confirmationIds)
    {
        ArgumentNullException.ThrowIfNull(confirmationIds);
#if DEBUG
        if (SampleMode.IsOn)
        {
            _sampleGone.UnionWith(confirmationIds.Select(id => (steamId, id)));
        }
#endif
        if (confirmationIds.Count > 0 && _latest.TryGetValue(steamId, out var check))
        {
            Publish(check with { Confirmations = [.. check.Confirmations.Where(c => !confirmationIds.Contains(c.Id))] });
        }
    }

    public void Dispose()
    {
        _run.Cancel();
        _run.Dispose();
        foreach (var loop in _loops.Values)
        {
            loop.Dispose();
        }
    }

    /// <summary>Whether this account is being checked right now, by its settings and what's on screen.</summary>
    public bool WillCheck(ulong steamId) => _loops.ContainsKey(steamId) && ShouldCheck(steamId);

    private bool ShouldCheck(ulong steamId)
    {
        var automation = AutomationFor(steamId);
        return automation.Checks != ConfirmationChecks.Never && (OnScreen || ChecksInBackground(automation));
    }

    private async Task RunAsync(ulong steamId, CancellationToken cancellationToken)
    {
        try
        {
            await Task.Delay(Jitter(TimeSpan.FromSeconds(5)), cancellationToken).ConfigureAwait(true);
            while (true)
            {
                if (!ShouldCheck(steamId))
                {
                    await _changed.Task.WaitAsync(cancellationToken).ConfigureAwait(true);

                    // Coming back: don't let every account fire at once.
                    await Task.Delay(Jitter(TimeSpan.FromSeconds(10)), cancellationToken).ConfigureAwait(true);
                    continue;
                }

                var wait = DueAt(steamId) - DateTime.UtcNow;
                if (wait <= TimeSpan.Zero)
                {
                    var pause = shell.RouteLimits.TakeTurn(shell.ConnectionFor(steamId).Proxy);
                    if (pause > TimeSpan.Zero)
                    {
                        await Task.Delay(pause, cancellationToken).ConfigureAwait(true);
                        if (!ShouldCheck(steamId) || shell.RouteLimits.PausedUntil(shell.ConnectionFor(steamId).Proxy) is not null)
                        {
                            continue;
                        }
                    }

                    await CheckAsync(steamId, cancellationToken).ConfigureAwait(true);
                    continue;
                }

                var untilNotice = NoteIfAutoAcceptStopped(steamId);
                var changed = _changed.Task;
                wait = untilNotice < wait ? untilNotice : wait;
                var planned = DateTime.UtcNow + wait;
                await Task.WhenAny(Task.Delay(wait, cancellationToken), changed).ConfigureAwait(true);
                cancellationToken.ThrowIfCancellationRequested();
                if (DateTime.UtcNow - planned > SpreadOut)
                {
                    // The computer slept past it, and past every other account's time too.
                    await Task.Delay(Jitter(SpreadOut), cancellationToken).ConfigureAwait(true);
                }
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // Locked, closed, or the account was removed.
        }
    }

    private Schedule ScheduleOf(ulong steamId)
    {
        if (!_schedules.TryGetValue(steamId, out var schedule))
        {
            _schedules[steamId] = schedule = new Schedule();
        }

        return schedule;
    }

    /// <summary>
    /// When this account is checked next. Worked out each time, so a new interval from Settings, or a pause that began
    /// because of another account on the same route, applies at once.
    /// </summary>
    private DateTime DueAt(ulong steamId)
    {
        var schedule = ScheduleOf(steamId);
        var interval = TimeSpan.FromSeconds(shell.ConfirmationPolicy.RefreshSeconds);
        var due = schedule.Due ?? (schedule.Failures == 0
            ? schedule.LastCheck + (interval * (1 + (schedule.Jitter / 2)))
            : schedule.LastCheck + (Backoff.After(schedule.Failures, interval) * (1 + (schedule.Jitter / 10))));
        return shell.RouteLimits.PausedUntil(shell.ConnectionFor(steamId).Proxy) is { } paused && paused.UtcDateTime > due
            ? paused.UtcDateTime
            : due;
    }

    /// <summary>Tells once when automatic accepting has stood still too long; returns when to look again.</summary>
    private TimeSpan NoteIfAutoAcceptStopped(ulong steamId)
    {
        var schedule = ScheduleOf(steamId);
        var rules = AutomationFor(steamId);
        bool paused = shell.RouteLimits.PausedUntil(shell.ConnectionFor(steamId).Proxy) is not null;
        if (paused)
        {
            schedule.FailingSince ??= DateTime.UtcNow;
        }

        if (schedule.ToldStopped || schedule.FailingSince is not { } since || !rules.AcceptsAny || !ChecksInBackground(rules))
        {
            return TimeSpan.MaxValue;
        }

        var left = since + AutoAcceptPatience - DateTime.UtcNow;
        if (left > TimeSpan.Zero)
        {
            return left;
        }

        schedule.ToldStopped = true;
        var kind = paused ? FailureKind.Limited : schedule.LastKind ?? FailureKind.Unexpected;
        AutoAcceptStopped?.Invoke(this, new AutoAcceptStoppedEvent(
            steamId, schedule.Name ?? steamId.ToString(CultureInfo.InvariantCulture), Reason(kind, schedule.ProxyDown)));
        return TimeSpan.MaxValue;
    }

    private Task CheckAsync(ulong steamId, CancellationToken cancellationToken)
    {
        if (_inFlight.TryGetValue(steamId, out var running))
        {
            return running;
        }

        var task = CheckAndForgetAsync(steamId, cancellationToken);
        if (!task.IsCompleted)
        {
            _inFlight[steamId] = task;
        }

        return task;
    }

    private async Task CheckAndForgetAsync(ulong steamId, CancellationToken cancellationToken)
    {
        var schedule = ScheduleOf(steamId);
        try
        {
            await CheckCoreAsync(steamId, schedule, mayAutoSignIn: true, cancellationToken).ConfigureAwait(true);
        }
        catch (Exception) when (cancellationToken.IsCancellationRequested)
        {
            // Locked or closed mid-check.
        }
        catch (Exception ex) when (ex is not (OutOfMemoryException or StackOverflowException))
        {
            // Whatever it was, this account is checked again later: automation must not stop without a word. Only the
            // type is logged when it's unexpected, because messages may quote what Steam sent.
            var kind = SteamFailure.KindOf(ex);
            if (kind == FailureKind.Unexpected)
            {
                Trace.WriteLine($"Checking {steamId} failed: {ex.GetType()}");
            }

            await FailAsync(steamId, schedule, kind, cancellationToken).ConfigureAwait(true);
        }
        finally
        {
            schedule.AskedByUser = false;
            _inFlight.Remove(steamId);
        }
    }

    private async Task CheckCoreAsync(ulong steamId, Schedule schedule, bool mayAutoSignIn, CancellationToken cancellationToken)
    {
        // First, so an account that can't be checked at all still waits for its next turn.
        schedule.Checked();
        if (shell.Vault is not { IsUnlocked: true } vault)
        {
            return;
        }

        var maFile = vault.Load(steamId);
        string name = schedule.Name = maFile.AccountName ?? steamId.ToString(CultureInfo.InvariantCulture);
        if (!maFile.FullyEnrolled && vault.GetDeviceProfile(steamId) is not null)
        {
            // Linked here but not active on Steam yet: nothing to load until the link is finished.
            Publish(new AccountCheck(steamId, [], Strings.LinkingNotFinished));
            return;
        }

        IReadOnlyList<MobileConfirmation> list;
        try
        {
#if DEBUG
            if (SampleMode.IsOn)
            {
                // UI review without a real account: sample rows, and sending is simulated.
                await Task.Delay(300, cancellationToken).ConfigureAwait(true);
                SampleFailures.ThrowIfAsked(steamId, shell.RouteLimits);
                list = [.. SampleConfirmations.Create().Where(c => !_sampleGone.Contains((steamId, c.Id)))];
            }
            else
#endif
            {
                if (string.IsNullOrEmpty(maFile.IdentitySecret) || string.IsNullOrEmpty(maFile.DeviceId))
                {
                    Publish(new AccountCheck(steamId, [], Strings.NoConfirmationSecret));
                    return;
                }

                list = await AccountConfirmations.GetAsync(
                    shell.ConnectionFor(steamId), maFile, m => ConfirmationSender.SaveIfUnlocked(vault, m), cancellationToken).ConfigureAwait(true);
            }
        }
        catch (SessionExpiredException) when (mayAutoSignIn)
        {
            // A saved password renews the session by itself.
            if (!await shell.TryAutoSignInAsync(steamId, cancellationToken).ConfigureAwait(true))
            {
                throw;
            }

            await CheckCoreAsync(steamId, schedule, mayAutoSignIn: false, cancellationToken).ConfigureAwait(true);
            return;
        }

        list = await AutoAcceptAsync(steamId, name, list, cancellationToken).ConfigureAwait(true);
        schedule.Succeeded();
        Announce(steamId, name, list);
        Publish(new AccountCheck(steamId, list));
    }

    /// <summary>Makes the account wait longer, and says why when it's worth saying.</summary>
    private async Task FailAsync(ulong steamId, Schedule schedule, FailureKind kind, CancellationToken cancellationToken)
    {
        schedule.Checked();
        schedule.Failures++;
        schedule.LastKind = kind;
        schedule.FailingSince ??= DateTime.UtcNow;
        bool say = kind == FailureKind.SignedOut || schedule.AskedByUser || schedule.Failures >= FailuresBeforeSaying
                   || _latest.GetValueOrDefault(steamId) is null or { Problem: not null };
        if (!say)
        {
            return;
        }

        // Fail-closed: a dead proxy stops the account, so find out whether that's what it is.
        if (kind == FailureKind.Unreachable && shell.Vault is { IsUnlocked: true } vault && vault.GetAccountProxyId(steamId) is { } proxyId)
        {
            await shell.CheckProxyIfStaleAsync(proxyId, cancellationToken).ConfigureAwait(true);
            if (cancellationToken.IsCancellationRequested)
            {
                return;
            }
        }

        schedule.ProxyDown = kind == FailureKind.Unreachable && IsProxyDead(steamId);
        Publish(Failed(steamId, kind));
    }

    private bool IsProxyDead(ulong steamId)
        => shell.Vault is { } vault && vault.GetAccountProxyId(steamId) is { } proxyId
           && vault.ListProxies().FirstOrDefault(p => p.Id == proxyId)?.Status == ProxyStatus.Dead;

    /// <summary>Sends what the account's automation allows in one request, logs it, and returns what's left.</summary>
    private async Task<IReadOnlyList<MobileConfirmation>> AutoAcceptAsync(
        ulong steamId, string name, IReadOnlyList<MobileConfirmation> list, CancellationToken cancellationToken)
    {
        var rules = AutomationFor(steamId);
        if (!rules.AcceptsAny || !ChecksInBackground(rules) || cancellationToken.IsCancellationRequested)
        {
            return list;
        }

        var picked = list
            .Where(c => AutoAccept.Selects(c, rules.Trades, rules.Market, rules.Purchases)
                        && _autoAttempts.GetValueOrDefault(c.Id) < MaxAutoAttempts)
            .ToList();
        if (picked.Count == 0)
        {
            return list;
        }

        var report = await shell.Sender.SendAsync(steamId, picked, accept: true, automatic: true).ConfigureAwait(true);
        cancellationToken.ThrowIfCancellationRequested();
        foreach (var confirmation in picked.Where(c => !ConfirmationSender.IsGone(report.Results[c.Id])))
        {
            _autoAttempts[confirmation.Id] = _autoAttempts.GetValueOrDefault(confirmation.Id) + 1;
        }

        // One whose answer was lost but that left the list is only in history: neither accepted nor failed for sure.
        foreach (var group in picked.Where(c => report.Results[c.Id] != AnswerResult.LostButGone).GroupBy(c => report.Results[c.Id] == AnswerResult.Done))
        {
            AutoAccepted?.Invoke(this, new ConfirmationEvent(steamId, name, [.. group], group.Key));
        }

        return [.. list.Where(c => !report.Results.TryGetValue(c.Id, out var result) || !ConfirmationSender.IsGone(result))];
    }

    private void Announce(ulong steamId, string name, IReadOnlyList<MobileConfirmation> list)
    {
        var ids = list.Select(c => c.Id).ToHashSet();
        if (!_known.TryGetValue(steamId, out var known))
        {
            _known[steamId] = ids;
            return;
        }

        var fresh = list.Where(c => !known.Contains(c.Id)).ToList();
        known.UnionWith(ids);
        if (fresh.Count > 0)
        {
            NewConfirmations?.Invoke(this, new ConfirmationEvent(steamId, name, fresh, Ok: true));
        }
    }

    private AccountCheck Failed(ulong steamId, FailureKind kind)
    {
        string problem = Reason(kind, ScheduleOf(steamId).ProxyDown);
        if (kind != FailureKind.SignedOut && ShouldCheck(steamId))
        {
            problem = string.Format(CultureInfo.CurrentCulture, NextTryFormat, problem, DueAt(steamId).ToLocalTime().ToString("t", CultureInfo.CurrentCulture));
        }

        return new AccountCheck(
            steamId, _latest.GetValueOrDefault(steamId)?.Confirmations ?? [], problem, ProblemNeedsLogin: kind == FailureKind.SignedOut, kind);
    }

    private static string Reason(FailureKind kind, bool proxyDown) => kind switch
    {
        FailureKind.Unreachable => proxyDown ? Strings.ProxyNotResponding : Strings.CantReachSteam,
        FailureKind.Limited => Strings.SteamLimiting,
        FailureKind.SignedOut => Strings.SignInToLoadConfirmations,
        _ => Strings.CantLoadConfirmations,
    };

    private void Publish(AccountCheck check)
    {
        _latest[check.SteamId] = check;
        Checked?.Invoke(this, check);
    }

    private static TaskCompletionSource NewSignal() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    private static TimeSpan Jitter(TimeSpan max)
        => TimeSpan.FromMilliseconds(RandomNumberGenerator.GetInt32(Math.Max(1, (int)max.TotalMilliseconds)));

    /// <summary>When one account was last checked, and how that has been going.</summary>
    private sealed class Schedule
    {
        public string? Name { get; set; }

        public DateTime LastCheck { get; private set; } = DateTime.MinValue;

        /// <summary>A time that replaces the usual interval once.</summary>
        public DateTime? Due { get; set; }

        /// <summary>0 to 1, drawn at each check, so accounts never fall into step.</summary>
        public double Jitter { get; private set; }

        public int Failures { get; set; }

        public FailureKind? LastKind { get; set; }

        public DateTime? FailingSince { get; set; }

        public bool ProxyDown { get; set; }

        public bool AskedByUser { get; set; }

        public bool ToldStopped { get; set; }

        public void Checked()
        {
            LastCheck = DateTime.UtcNow;
            Jitter = RandomNumberGenerator.GetInt32(1000) / 1000.0;
            Due = null;
        }

        public void Succeeded()
        {
            Checked();
            Failures = 0;
            LastKind = null;
            FailingSince = null;
            ProxyDown = false;
            ToldStopped = false;
        }
    }
}
