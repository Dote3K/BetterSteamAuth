using System.Globalization;
using System.Text;
using BetterSteamAuth.App.Resources;
using BetterSteamAuth.App.Services;
using BetterSteamAuth.Steam;

namespace BetterSteamAuth.App.ViewModels;

/// <summary>
/// The accounts with their codes and waiting confirmations, kept up to date from the monitor. The main window and the
/// tray flyout each have their own; an answer given in one shows in the other.
/// </summary>
public sealed class AccountBoard : IDisposable
{
    private static readonly CompositeFormat AutoAcceptsTipFormat = CompositeFormat.Parse(Strings.AutoAcceptsTip);

    private readonly ShellViewModel _shell;
    private readonly Action<AccountItemViewModel, ConfirmationItemViewModel> _open;
    private readonly CancellationTokenSource _closed = new();
    private readonly List<AccountItemViewModel> _all = [];

    /// <param name="open">Opens the review of one confirmation.</param>
    public AccountBoard(ShellViewModel shell, Action<AccountItemViewModel, ConfirmationItemViewModel> open)
    {
        ArgumentNullException.ThrowIfNull(shell);
        _shell = shell;
        _open = open;
        var vault = shell.Vault ?? throw new InvalidOperationException("No vault is open.");
        foreach (var entry in vault.ListAccounts())
        {
            var maFile = vault.Load(entry.SteamId);
            if (string.IsNullOrEmpty(maFile.SharedSecret))
            {
                continue;
            }

            var automation = shell.Monitor.AutomationFor(entry.SteamId);
            _all.Add(new AccountItemViewModel(
                entry.SteamId,
                maFile.AccountName ?? entry.SteamId.ToString(CultureInfo.InvariantCulture),
                Convert.FromBase64String(maFile.SharedSecret),
                shell.ConnectionFor(entry.SteamId).Clock)
            {
                // Only accounts linked here (they have a device profile) can be unfinished; imported
                // maFiles from other tools may lack fully_enrolled.
                IsLinkPending = !maFile.FullyEnrolled && vault.GetDeviceProfile(entry.SteamId) is not null,
                AutoAccepts = automation.AcceptsAny && shell.Monitor.ChecksInBackground(automation),
                AutomationTip = string.Format(
                    CultureInfo.CurrentCulture, AutoAcceptsTipFormat, AutomationViewModel.Summary(automation, checksInBackground: true)),
            });
        }

        shell.Monitor.Checked += OnChecked;
        foreach (var account in _all)
        {
            if (shell.Monitor.Latest(account.SteamId) is { } latest)
            {
                Show(account, latest);
            }
        }
    }

    public IReadOnlyList<AccountItemViewModel> Accounts => _all;

    /// <summary>After an account's confirmations or problem changed.</summary>
    public event EventHandler? Changed;

    /// <summary>Sends one row, or one account's part of a batch in a single request.</summary>
    public async Task AnswerAsync(AccountItemViewModel account, IReadOnlyList<ConfirmationItemViewModel> items, bool accept)
    {
        ArgumentNullException.ThrowIfNull(account);
        var report = await _shell.Sender.SendAsync(account.SteamId, [.. items.Select(i => i.Confirmation)], accept).ConfigureAwait(true);
        account.ShowAnswers(items, report);
        Changed?.Invoke(this, EventArgs.Empty);
    }

    public void RefreshCodes()
    {
        foreach (var account in _all)
        {
            account.RefreshIfRotated();
        }
    }

    public void Dispose()
    {
        _shell.Monitor.Checked -= OnChecked;
        _closed.Cancel();
        _closed.Dispose();
        foreach (var account in _all)
        {
            account.ForgetSecret();
        }
    }

    private void OnChecked(object? sender, AccountCheck check)
    {
        if (_all.Find(a => a.SteamId == check.SteamId) is { } account)
        {
            Show(account, check);
            Changed?.Invoke(this, EventArgs.Empty);
        }
    }

    /// <summary>Shows an account's latest check: its confirmations, and why they couldn't be loaded if they couldn't.</summary>
    private void Show(AccountItemViewModel account, AccountCheck check)
    {
        account.ShowProblem(check);
        if (check.Problem is not null && check.Confirmations.Count == 0)
        {
            return;
        }

        account.SetConfirmations(check.Confirmations, c => new ConfirmationItemViewModel(
            c, account.Name, _shell.ConfirmationPolicy, (item, accept) => AnswerAsync(account, [item], accept))
        { Open = item => _open(account, item), Picture = SamplePicture(c) });
        if (!SampleMode.IsOn && check.Problem is null)
        {
            _ = LoadPicturesAsync(account, _shell.ConnectionFor(account.SteamId), _closed.Token);
        }
    }

    private static Avalonia.Media.Imaging.Bitmap? SamplePicture(MobileConfirmation confirmation)
#if DEBUG
        => SampleMode.IsOn ? SampleConfirmations.Picture(confirmation) : null;
#else
        => null;
#endif

    /// <summary>Avatars and item images for new rows, one at a time through the account's connection.</summary>
    private static async Task LoadPicturesAsync(AccountItemViewModel account, AccountConnection connection, CancellationToken cancellationToken)
    {
        try
        {
            foreach (var item in account.Confirmations.Where(c => c.WantsPicture && !c.PictureRequested).ToList())
            {
                item.PictureRequested = true;
                item.Picture = await SteamImages.LoadAsync(connection, item.Confirmation.Icon, cancellationToken).ConfigureAwait(true);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // Page closed.
        }
    }
}
