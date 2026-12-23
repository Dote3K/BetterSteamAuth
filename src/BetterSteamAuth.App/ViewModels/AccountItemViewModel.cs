using System.Collections.ObjectModel;
using BetterSteamAuth.App.Resources;
using BetterSteamAuth.Core.Guard;
using BetterSteamAuth.Steam;
using CommunityToolkit.Mvvm.ComponentModel;

namespace BetterSteamAuth.App.ViewModels;

/// <summary>One account in the list. Holds its shared secret only while the app is unlocked.</summary>
public sealed partial class AccountItemViewModel(ulong steamId, string name, byte[] sharedSecret, SteamClock clock)
    : ObservableObject
{
    /// <summary>When fewer seconds are left, copying copies the next code instead.</summary>
    private const int CopyNextThreshold = 5;

    private long _period = -1;

    public ulong SteamId { get; } = steamId;

    public string Name { get; } = name;

    public SteamClock Clock { get; } = clock;

    /// <summary>Automation accepts some confirmations on this account by itself (shown as a small bolt).</summary>
    public bool AutoAccepts { get; init; }

    /// <summary>"Accepts automatically: Trades · Market listings".</summary>
    public string? AutomationTip { get; init; }

    [ObservableProperty]
    public partial string Code { get; private set; } = "";

    public ObservableCollection<ConfirmationItemViewModel> Confirmations { get; } = [];

    /// <summary>Multi-select and bulk actions on this account's confirmations; set the first time it is selected.</summary>
    [ObservableProperty]
    public partial InboxViewModel? Selection { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasPending), nameof(ShowNothingToConfirm))]
    public partial int PendingCount { get; private set; }

    public bool HasPending => PendingCount > 0;

    /// <summary>Why confirmations can't load (shown as a banner and a warning icon), or null.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasProblem), nameof(ShowNothingToConfirm), nameof(ShowProblemHere))]
    public partial string? Problem { get; private set; }

    public bool HasProblem => Problem is not null;

    public FailureKind? ProblemKind { get; private set; }

    /// <summary>The window says once that no account can reach Steam.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowProblemHere))]
    public partial bool ProblemShownAbove { get; set; }

    public bool ShowProblemHere => HasProblem && !ProblemShownAbove;

    public void ShowProblem(Services.AccountCheck check)
    {
        ArgumentNullException.ThrowIfNull(check);
        ProblemKind = check.Kind;
        ProblemNeedsLogin = check.ProblemNeedsLogin;
        Problem = check.Problem;
    }

    /// <summary>What became of rows that were sent: answered ones leave, the others say why they're still here.</summary>
    public void ShowAnswers(IReadOnlyList<ConfirmationItemViewModel> items, AnswerReport report)
    {
        ArgumentNullException.ThrowIfNull(items);
        ArgumentNullException.ThrowIfNull(report);
        if (report.SignedOut)
        {
            ProblemKind = FailureKind.SignedOut;
            ProblemNeedsLogin = true;
            Problem = Strings.SignInToLoadConfirmations;
        }

        foreach (var item in items)
        {
            var result = report.Results[item.Id];
            if (Services.ConfirmationSender.IsGone(result))
            {
                Remove(item);
            }
            else
            {
                item.LeaveBatch();
                item.Error = result == AnswerResult.Lost ? Strings.NoAnswerRefresh : Strings.ConfirmationFailed;
            }
        }
    }

    /// <summary>Whether the problem is fixed by signing in again.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanRefreshProblem))]
    public partial bool ProblemNeedsLogin { get; private set; }

    /// <summary>Linked in this app but not activated yet.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanRefreshProblem))]
    public partial bool IsLinkPending { get; set; }

    public bool CanRefreshProblem => !ProblemNeedsLogin && !IsLinkPending;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowNothingToConfirm))]
    public partial bool HasLoaded { get; private set; }

    public bool ShowNothingToConfirm => HasLoaded && PendingCount == 0 && !HasProblem && !HasSignIns;

    /// <summary>Sign-ins waiting for approval, above the confirmations. Not counted in any badge.</summary>
    public ObservableCollection<SignInRowViewModel> SignIns { get; } = [];

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowNothingToConfirm))]
    public partial bool HasSignIns { get; private set; }

    /// <summary>Shown after Refresh when waiting sign-ins couldn't be listed.</summary>
    [ObservableProperty]
    public partial string? SignInCheckError { get; set; }

    public void SetSignIns(IReadOnlyList<SignInRequest> latest, Func<SignInRequest, SignInRowViewModel> create)
    {
        var existing = SignIns.ToDictionary(s => s.Request.ClientId);
        SignIns.Clear();
        foreach (var request in latest.DistinctBy(r => r.ClientId))
        {
            SignIns.Add(existing.GetValueOrDefault(request.ClientId) ?? create(request));
        }

        HasSignIns = SignIns.Count > 0;
    }

    /// <summary>Regenerates the code when this account's Steam time enters a new period.</summary>
    public void RefreshIfRotated()
    {
        long now = Clock.Now;
        long period = now / SteamGuardCode.PeriodSeconds;
        if (period != _period)
        {
            _period = period;
            Code = SteamGuardCode.Generate(sharedSecret, now);
        }
    }

    /// <summary>The current code, or the next one when this one is about to run out.</summary>
    public string CodeToCopy()
    {
        long now = Clock.Now;
        return SteamGuardCode.Generate(
            sharedSecret, SteamGuardCode.SecondsRemaining(now) <= CopyNextThreshold ? now + SteamGuardCode.PeriodSeconds : now);
    }

    /// <summary>Shown for a moment in place of the code in the tray flyout.</summary>
    [ObservableProperty]
    public partial bool JustCopied { get; set; }

    /// <summary>
    /// Replaces the list with what Steam returned, keeping rows the user is acting on
    /// (their undo window or send is still running).
    /// </summary>
    public void SetConfirmations(IReadOnlyList<MobileConfirmation> latest, Func<MobileConfirmation, ConfirmationItemViewModel> create)
    {
        var existing = Confirmations.ToDictionary(c => c.Id);
        var busy = Confirmations.Where(c => !c.IsIdle).ToList();
        var next = latest.Select(c => existing.Remove(c.Id, out var kept) ? kept : create(c)).ToList();

        // Rows still in an undo window or being sent stay until they finish.
        next.AddRange(busy.Where(b => !next.Contains(b)));
        Confirmations.Clear();
        foreach (var row in next)
        {
            Confirmations.Add(row);
        }

        HasLoaded = true;
        UpdateCount();
    }

    public void Remove(ConfirmationItemViewModel item)
    {
        Confirmations.Remove(item);
        UpdateCount();
    }

    public void ForgetSecret()
    {
        foreach (var confirmation in Confirmations)
        {
            confirmation.Abandon();
        }

        System.Security.Cryptography.CryptographicOperations.ZeroMemory(sharedSecret);
    }

    private void UpdateCount() => PendingCount = Confirmations.Count;
}
