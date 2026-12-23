using System.Collections.ObjectModel;
using System.Globalization;
using System.Text;
using Avalonia.Threading;
using BetterSteamAuth.App.Resources;
using BetterSteamAuth.Core.Guard;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace BetterSteamAuth.App.ViewModels;

/// <summary>
/// The small window at the tray icon: every account's code, and all waiting confirmations. While the app is locked it
/// only offers to unlock.
/// </summary>
public sealed partial class TrayFlyoutViewModel : ObservableObject, IDisposable
{
    private static readonly CompositeFormat ConfirmationsFormat = CompositeFormat.Parse(Strings.TrayConfirmationsFormat);
    private static readonly CompositeFormat SecondsFormat = CompositeFormat.Parse(Strings.TraySecondsFormat);
    private static readonly CompositeFormat FailedFormat = CompositeFormat.Parse(Strings.AccountsFailedFormat);
    private static readonly TimeSpan CopiedShows = TimeSpan.FromMilliseconds(700);

    private readonly ShellViewModel _shell;
    private readonly AccountBoard? _board;
    private readonly DispatcherTimer _timer;

    public TrayFlyoutViewModel(ShellViewModel shell)
    {
        ArgumentNullException.ThrowIfNull(shell);
        _shell = shell;
        if (shell.Vault is { IsUnlocked: true })
        {
            _board = new AccountBoard(shell, (account, item) =>
            {
                CloseRequested?.Invoke(this, EventArgs.Empty);
                shell.OpenReview(account.SteamId, item.Id);
            });
            _board.Changed += (_, _) => UpdateConfirmations();
            ApplyFilter();
        }

        Tick();
        _timer = new DispatcherTimer(TimeSpan.FromMilliseconds(250), DispatcherPriority.Normal, (_, _) => Tick());
    }

    /// <summary>The window should close: something was copied, or the main window takes over.</summary>
    public event EventHandler? CloseRequested;

    public bool IsLocked => _board is null;

    public int AccountCount => _board?.Accounts.Count ?? 0;

    public ObservableCollection<AccountItemViewModel> Accounts { get; } = [];

    /// <summary>The accounts that have confirmations waiting.</summary>
    public ObservableCollection<AccountItemViewModel> Waiting { get; } = [];

    [ObservableProperty]
    public partial AccountItemViewModel? Selected { get; set; }

    [ObservableProperty]
    public partial string SearchText { get; set; } = "";

    partial void OnSearchTextChanged(string value) => ApplyFilter();

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowCodes))]
    public partial bool ShowConfirmations { get; set; }

    public bool ShowCodes
    {
        get => !ShowConfirmations;
        set => ShowConfirmations = !value;
    }

    /// <summary>"Confirmations 3", or without a number when there are none.</summary>
    [ObservableProperty]
    public partial string ConfirmationsLabel { get; private set; } = Strings.Confirmations;

    /// <summary>Said in place of an empty list: nothing waiting, or not known yet.</summary>
    [ObservableProperty]
    public partial string? EmptyText { get; private set; }

    [ObservableProperty]
    public partial string? FailedText { get; private set; }

    [ObservableProperty]
    public partial string? FailedNames { get; private set; }

    [ObservableProperty]
    public partial string SecondsLeftText { get; private set; } = "";

    /// <summary>An answer is waiting out its undo time or being sent: it goes on while the flyout is closed.</summary>
    public bool IsBusy => _board?.Accounts.Any(a => a.Confirmations.Any(c => !c.IsIdle)) == true;

    public void Opened()
    {
        SearchText = "";
        ShowConfirmations = IsBusy;
        Tick();
        UpdateConfirmations();
        _timer.Start();
    }

    public void Closed() => _timer.Stop();

    public void Dispose()
    {
        _timer.Stop();
        _board?.Dispose();
    }

    /// <summary>Moves the selection in the code list while the search box keeps the focus.</summary>
    public void MoveSelection(int by)
    {
        if (Accounts.Count > 0)
        {
            int at = Selected is null ? -1 : Accounts.IndexOf(Selected);
            Selected = Accounts[Math.Clamp(at + by, 0, Accounts.Count - 1)];
        }
    }

    [RelayCommand]
    private async Task CopyAsync(AccountItemViewModel? account)
    {
        account ??= Selected;
        if (account is null || account.JustCopied)
        {
            return;
        }

        await _shell.Platform.CopyTextAsync(account.CodeToCopy()).ConfigureAwait(true);
        account.JustCopied = true;
        await Task.Delay(CopiedShows).ConfigureAwait(true);
        account.JustCopied = false;
        CloseRequested?.Invoke(this, EventArgs.Empty);
    }

    [RelayCommand]
    private void OpenApp()
    {
        CloseRequested?.Invoke(this, EventArgs.Empty);
        _shell.BringToFront?.Invoke();
    }

    private void Tick()
    {
        if (_board is null)
        {
            return;
        }

        _board.RefreshCodes();
        long now = _board.Accounts is [var first, ..] ? first.Clock.Now : DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        SecondsLeftText = string.Format(CultureInfo.CurrentCulture, SecondsFormat, SteamGuardCode.SecondsRemaining(now));
    }

    private void ApplyFilter()
    {
        var selected = Selected;
        Accounts.Clear();
        foreach (var account in Matching())
        {
            Accounts.Add(account);
        }

        Selected = selected is not null && SearchText.Length == 0 && Accounts.Contains(selected) ? selected
            : Accounts.Count > 0 ? Accounts[0] : null;
        UpdateConfirmations();
    }

    private IEnumerable<AccountItemViewModel> Matching()
        => _board?.Accounts.Where(a => a.Name.Contains(SearchText.Trim(), StringComparison.OrdinalIgnoreCase)) ?? [];

    private void UpdateConfirmations()
    {
        if (_board is null)
        {
            return;
        }

        int total = _board.Accounts.Sum(a => a.PendingCount);
        ConfirmationsLabel = total > 0 ? string.Format(CultureInfo.CurrentCulture, ConfirmationsFormat, total) : Strings.Confirmations;

        // Changed in place: replacing every row would lose the one under the pointer.
        var waiting = Matching().Where(a => a.HasPending).ToList();
        if (!waiting.SequenceEqual(Waiting))
        {
            Waiting.Clear();
            waiting.ForEach(Waiting.Add);
        }

        var failed = Matching().Where(a => a.HasProblem).Select(a => a.Name).ToList();
        FailedText = failed.Count > 0 ? string.Format(CultureInfo.CurrentCulture, FailedFormat, failed.Count) : null;
        FailedNames = failed.Count > 0 ? string.Join(", ", failed) : null;
        EmptyText = waiting.Count > 0 ? null
            : Matching().Any(a => !a.HasLoaded && !a.HasProblem && _shell.Monitor.WillCheck(a.SteamId)) ? Strings.TrayChecking
            : Strings.NothingToConfirm;
    }
}
