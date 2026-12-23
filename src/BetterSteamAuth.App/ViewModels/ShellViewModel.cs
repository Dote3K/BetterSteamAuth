using System.Diagnostics;
using System.Reflection;
using BetterSteamAuth.App.Services;
using BetterSteamAuth.Steam;
using BetterSteamAuth.Steam.Network;
using BetterSteamAuth.Storage;
using BetterSteamAuth.App.Resources;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Irihi.Avalonia.Shared.Contracts;
using Ursa.Controls;

namespace BetterSteamAuth.App.ViewModels;

/// <summary>Owns the vault and decides which page fills the window: first run, unlock, import or main.</summary>
public sealed partial class ShellViewModel : ObservableObject, IDisposable
{
    private static readonly TimeSpan TimeSyncInterval = TimeSpan.FromHours(1);
    private static readonly TimeSpan ProxyCheckInterval = TimeSpan.FromMinutes(15);

    public const string AutoLockKey = "security.auto_lock_minutes";
    public const string BackgroundCheckKey = "confirmations.background_check";
    public const int DefaultAutoLockMinutes = 15;

    private readonly Dictionary<ulong, (AccountConnection Connection, CancellationTokenSource Stop)> _connections = [];
    private CancellationTokenSource _background = new();
    private bool _proxyChecksRunning;
    private NetworkPolicy _network = new(new NetworkOptions());
    private readonly Avalonia.Threading.DispatcherTimer _idleTimer = new() { Interval = TimeSpan.FromSeconds(30) };
    private readonly Avalonia.Threading.DispatcherTimer _autoBackupTimer = new() { Interval = TimeSpan.FromHours(1) };
    private DateTime _lastActivity = DateTime.UtcNow;
    private bool _minimized;
    private bool _historyMaintained;
    private bool _checkInBackground;

    public ShellViewModel(string dataFolder, IPlatformServices platform)
    {
        DataFolder = dataFolder;
        Platform = platform;
        _idleTimer.Tick += (_, _) =>
        {
            LockIfIdle();
            NoticeWakingUp();
        };
        _idleTimer.Start();
        AutoBackup = new AutoBackup(() => Vault);
        Monitor = new ConfirmationMonitor(this);
        Sender = new ConfirmationSender(this);
        SignIns = new SignInRequests(this);
        System.Net.NetworkInformation.NetworkChange.NetworkAddressChanged += OnNetworkChanged;
        _ = new ConfirmationNotifier(Monitor, () => NotifyEnabled, () => Tray, OpenAccountFromNotification);
        Updater = new Updater(() => Vault);
        _autoBackupTimer.Tick += (_, _) =>
        {
            CheckAutoBackup();
            Updater.CheckIfDue();
        };
        _autoBackupTimer.Start();

        if (!Vault.Exists(dataFolder))
        {
            CurrentPage = new FirstRunViewModel(this);
            return;
        }

        try
        {
            Vault = Vault.Open(dataFolder);
        }
        catch (VaultTooNewException)
        {
            // Saved by a newer version: open nothing, change nothing, offer the update.
            CurrentPage = new DataTooNewViewModel(this);
            return;
        }

        LoadNetworkOptions();
        if (Vault.IsUnlocked || UnlockWithRememberedKey())
        {
            ShowMain();
        }
        else
        {
            ShowUnlock();
        }
    }

    public string DataFolder { get; }

    public IPlatformServices Platform { get; }

    public Vault? Vault { get; private set; }

    [ObservableProperty]
    public partial ObservableObject? CurrentPage { get; private set; }

    private static readonly System.Text.CompositeFormat UnexpectedErrorFormat = System.Text.CompositeFormat.Parse(Strings.UnexpectedErrorFormat);

    /// <summary>An error nothing else handled, shown in a bar at the bottom of the window until dismissed.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasUnexpectedError))]
    public partial string? UnexpectedError { get; private set; }

    public bool HasUnexpectedError => UnexpectedError is not null;

    /// <summary>Keeps the app running after an unhandled error on the UI thread, and says so instead of closing.</summary>
    public void ReportUnexpected(Exception exception)
    {
        Trace.WriteLine($"Unhandled: {exception}");
        UnexpectedError = string.Format(System.Globalization.CultureInfo.CurrentCulture, UnexpectedErrorFormat, exception.Message);
    }

    [RelayCommand]
    private void DismissUnexpectedError() => UnexpectedError = null;

    public NetworkOptions NetworkOptions => _network.Options;

    public ConfirmationPolicy ConfirmationPolicy { get; } = new();

    /// <summary>Checks every account for confirmations while unlocked, whichever page is open.</summary>
    public ConfirmationMonitor Monitor { get; }

    public ConfirmationSender Sender { get; }

    /// <summary>Which routes to Steam are being limited. Kept while locked: locking doesn't change Steam's mind.</summary>
    public RouteLimits RouteLimits { get; } = new();

    public SignInRequests SignIns { get; }

    partial void OnCurrentPageChanged(ObservableObject? value) => UpdateConfirmationChecks();

    public void SetAcceptTradesInBulk(bool value)
    {
        ConfirmationPolicy.AcceptTradesInBulk = value;
        Vault?.SetSetting(ConfirmationPolicy.BulkTradesKey, value ? "on" : "off");
    }

    public void SetRefreshSeconds(int seconds)
    {
        ConfirmationPolicy.RefreshSeconds = seconds;
        Vault?.SetSetting(ConfirmationPolicy.RefreshKey, seconds.ToString(System.Globalization.CultureInfo.InvariantCulture));
    }

    public void SetUndoEnabled(bool value)
    {
        ConfirmationPolicy.UndoEnabled = value;
        Vault?.SetSetting(ConfirmationPolicy.UndoKey, value ? "on" : "off");
    }

    public NetworkPolicy Network => _network;

    /// <summary>Raised on the UI thread after proxy health was rechecked.</summary>
    public event EventHandler? ProxyHealthChanged;

    public void UseVault(Vault vault)
    {
        // Network settings chosen during setup, before there was a vault to keep them in.
        var chosenBefore = Vault is null ? _network.Options : null;
        Vault = vault;
        if (chosenBefore is not null && chosenBefore != new NetworkOptions()
            && vault.GetSetting(NetworkOptions.SniBypassKey) is null && vault.GetSetting(NetworkOptions.EncryptedDnsKey) is null)
        {
            vault.SetSetting(NetworkOptions.SniBypassKey, chosenBefore.SniBypass.ToString().ToLowerInvariant());
            vault.SetSetting(NetworkOptions.EncryptedDnsKey, chosenBefore.EncryptedDns.ToString().ToLowerInvariant());
        }

        LoadNetworkOptions();
        _lastActivity = DateTime.UtcNow;
    }

    /// <summary>Minutes without input before the app locks itself; 0 means never.</summary>
    public int AutoLockMinutes
    {
        get => int.TryParse(Vault?.GetSetting(AutoLockKey), out int minutes) ? minutes : DefaultAutoLockMinutes;
        set => Vault?.SetSetting(AutoLockKey, value.ToString(System.Globalization.CultureInfo.InvariantCulture));
    }

    public bool IsRemembered => RememberedKey.Exists(DataFolder);

    /// <summary>Saves or forgets the data key on this device (DPAPI). Needs the app unlocked to save.</summary>
    public void SetRemembered(bool remember)
    {
        if (!remember)
        {
            RememberedKey.Forget(DataFolder);
            return;
        }

        if (Vault is not { IsEncrypted: true, IsUnlocked: true } vault)
        {
            return;
        }

        byte[] key = vault.ExportDataKey();
        try
        {
            RememberedKey.Save(DataFolder, key);
        }
        finally
        {
            System.Security.Cryptography.CryptographicOperations.ZeroMemory(key);
        }
    }

    public const string NotifyKey = "confirmations.notify";
    public const string TrayKey = "app.tray";
    private const string TrayNoticeKey = "app.tray_notice_shown";

    /// <summary>The notification-area icon (Windows), which also shows notifications. Set by the app at startup.</summary>
    public ITrayIcon? Tray { get; set; }

    /// <summary>Set by the window: shows it again from the tray or minimized, and brings it to the front.</summary>
    public Action? BringToFront { get; set; }

    /// <summary>Windows notifications for new confirmations and automatic actions. Off by default.</summary>
    public bool NotifyEnabled
    {
        get => Vault?.GetSetting(NotifyKey) == "on";
        set => Vault?.SetSetting(NotifyKey, value ? "on" : "off");
    }

    /// <summary>Closing the window hides it to the tray instead of quitting. Off by default.</summary>
    public bool KeepInTray
    {
        get => Tray is not null && Vault?.GetSetting(TrayKey) == "on";
        set => Vault?.SetSetting(TrayKey, value ? "on" : "off");
    }

    public bool CanLockNow => Vault is { IsEncrypted: true, IsUnlocked: true };

    /// <summary>The window was closed to the tray. The first time ever, a notification says the app is still running.</summary>
    public void HiddenToTray()
    {
        SetMinimized(true);
        if (Vault?.GetSetting(TrayNoticeKey) != "on")
        {
            Vault?.SetSetting(TrayNoticeKey, "on");
            Tray?.Notify(Strings.AppName, Strings.TrayStillRunning);
        }
    }

    /// <summary>The app is about to lock: nothing may keep showing or sending anything.</summary>
    public event EventHandler? Locking;

    /// <summary>
    /// Opens a confirmation's review from the tray flyout. Pages that only show things make way for it; something in
    /// progress, such as linking an account, is left as it is.
    /// </summary>
    public void OpenReview(ulong steamId, ulong confirmationId)
    {
        BringToFront?.Invoke();
        if (CurrentPage is SettingsViewModel or AccountDetailsViewModel or AutomationViewModel or HistoryViewModel
            or ProxiesViewModel or RemovedAccountsViewModel)
        {
            ShowMain(steamId);
        }

        (CurrentPage as MainViewModel)?.OpenReview(steamId, confirmationId);
    }

    /// <summary>A notification was clicked: show the window and, on the main page, select the account.</summary>
    private void OpenAccountFromNotification(ulong steamId)
    {
        BringToFront?.Invoke();
        if (CurrentPage is MainViewModel main)
        {
            main.SelectAccount(steamId);
        }
    }

    public const string HistoryDaysKey = "confirmations.history_days";

    public static IReadOnlyList<int> HistoryDayChoices { get; } = [30, 90, 365];

    public const int DefaultHistoryDays = 90;

    /// <summary>How long confirmation history is kept. Lowering it deletes older entries right away.</summary>
    public int HistoryDays
    {
        get => int.TryParse(Vault?.GetSetting(HistoryDaysKey), out int days) && HistoryDayChoices.Contains(days) ? days : DefaultHistoryDays;
        set
        {
            Vault?.SetSetting(HistoryDaysKey, value.ToString(System.Globalization.CultureInfo.InvariantCulture));
            Vault?.MaintainHistory(value);
        }
    }

    /// <summary>Keep checking confirmations while the window is minimized. Off by default.</summary>
    public bool CheckInBackground
    {
        get => _checkInBackground;
        set
        {
            _checkInBackground = value;
            Vault?.SetSetting(BackgroundCheckKey, value ? "on" : "off");
            UpdateConfirmationChecks();
        }
    }

    /// <summary>Called by the window when it's minimized or restored.</summary>
    public void SetMinimized(bool minimized)
    {
        _minimized = minimized;
        UpdateConfirmationChecks();
    }

    private bool _flyoutOpen;

    /// <summary>The tray flyout shows confirmations too, so they're checked while it's open.</summary>
    public void SetFlyoutOpen(bool open)
    {
        _flyoutOpen = open;
        UpdateConfirmationChecks();
    }

    /// <summary>Called on any keyboard or mouse input; resets the auto-lock countdown.</summary>
    public void NoteActivity() => _lastActivity = DateTime.UtcNow;

    private const string AutoSignInPausedPrefix = "signin.paused.";
    private static readonly TimeSpan AutoSignInInterval = TimeSpan.FromMinutes(15);
    private readonly Dictionary<ulong, DateTime> _lastAutoSignIn = [];
    private readonly HashSet<ulong> _signingIn = [];
    private IDialogContext? _dialog;

    /// <summary>The app is signing this account in by itself right now.</summary>
    public bool IsSigningIn(ulong steamId) => _signingIn.Contains(steamId);

    /// <summary>Automatic sign-in stopped after a wrong password or an email code; a manual sign-in resumes it.</summary>
    public bool IsAutoSignInPaused(ulong steamId)
        => Vault?.GetSetting(AutoSignInPausedPrefix + steamId.ToString(System.Globalization.CultureInfo.InvariantCulture)) == "on";

    public void SetAutoSignInPaused(ulong steamId, bool paused)
        => Vault?.SetSetting(AutoSignInPausedPrefix + steamId.ToString(System.Globalization.CultureInfo.InvariantCulture), paused ? "on" : "off");

    /// <summary>
    /// Signs in again with the account's saved password, through its own connection. At most once per
    /// account every 15 minutes. Returns true when the session was renewed.
    /// </summary>
    public async Task<bool> TryAutoSignInAsync(ulong steamId, CancellationToken cancellationToken)
    {
        if (Vault is not { IsUnlocked: true } vault || !vault.HasSteamPassword(steamId) || IsAutoSignInPaused(steamId)
            || (_lastAutoSignIn.TryGetValue(steamId, out var last) && DateTime.UtcNow - last < AutoSignInInterval))
        {
            return false;
        }

        _lastAutoSignIn[steamId] = DateTime.UtcNow;
        var maFile = vault.Load(steamId);
        if (string.IsNullOrEmpty(maFile.AccountName) || vault.GetSteamPassword(steamId) is not { } password)
        {
            return false;
        }

        byte[]? sharedSecret = string.IsNullOrEmpty(maFile.SharedSecret) ? null : Convert.FromBase64String(maFile.SharedSecret);
        _signingIn.Add(steamId);
        try
        {
            // An email code can't be answered without the user: give up and let them sign in by hand.
            var tokens = await SteamLogin.LoginAsync(
                ConnectionFor(steamId), maFile.AccountName, password, sharedSecret,
                _ => Task.FromResult<string?>(null), vault.GetDeviceProfile(steamId), cancellationToken).ConfigureAwait(true);
            LoginViewModel.ApplyTokens(maFile, tokens);
            vault.Save(maFile);
            return true;
        }
        catch (LoginFailedException ex) when (ex.Result is SteamKit2.EResult.InvalidPassword)
        {
            SetAutoSignInPaused(steamId, paused: true);
            return false;
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            SetAutoSignInPaused(steamId, paused: true);
            return false;
        }
        catch (Exception ex) when (ex is LoginFailedException or HttpRequestException)
        {
            // Rate limits and network trouble: try again in the next window.
            return false;
        }
        finally
        {
            _signingIn.Remove(steamId);
            if (sharedSecret is not null)
            {
                System.Security.Cryptography.CryptographicOperations.ZeroMemory(sharedSecret);
            }
        }
    }

    /// <summary>Saves new network settings and rebuilds every account connection with them.</summary>
    public void ApplyNetworkOptions(NetworkOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        Vault?.SetSetting(NetworkOptions.SniBypassKey, options.SniBypass.ToString().ToLowerInvariant());
        Vault?.SetSetting(NetworkOptions.EncryptedDnsKey, options.EncryptedDns.ToString().ToLowerInvariant());
        CloseConnections();
        _network.Dispose();
        _network = new NetworkPolicy(options);
        Monitor.RetryUnreachable();
    }

    /// <summary>
    /// The account's own connection with its assigned proxy, created on first use; starts its clock sync.
    /// </summary>
    public AccountConnection ConnectionFor(ulong steamId)
    {
        if (!_connections.TryGetValue(steamId, out var entry))
        {
            var proxy = Vault?.GetAccountProxyId(steamId) is { } proxyId ? Vault.GetProxySettings(proxyId) : null;
            var connection = new AccountConnection(steamId, proxy, _network, RouteLimits);
            var stop = CancellationTokenSource.CreateLinkedTokenSource(_background.Token);
            entry = (connection, stop);
            _connections[steamId] = entry;
            _ = TimeSync.RunAsync(
                connection,
                TimeSyncInterval,
                ex => Trace.WriteLine($"Time sync failed for {steamId}: {ex.Message}"),
                stop.Token);
        }

        return entry.Connection;
    }

    /// <summary>Drops one account's connection so the next request uses its current proxy.</summary>
    public void ResetConnection(ulong steamId)
    {
        if (_connections.Remove(steamId, out var entry))
        {
            entry.Stop.Cancel();
            entry.Stop.Dispose();
            entry.Connection.Dispose();
        }

        Monitor.Retry(steamId);
    }

    private static readonly TimeSpan ProxyCheckStale = TimeSpan.FromMinutes(1);
    private readonly Dictionary<long, (DateTime At, Task Check)> _proxyChecks = [];

    /// <summary>
    /// Checks a proxy that an account just failed through, unless that happened within the last minute. Accounts that
    /// share it share the check.
    /// </summary>
    public Task CheckProxyIfStaleAsync(long proxyId, CancellationToken cancellationToken)
    {
        if (!_proxyChecks.TryGetValue(proxyId, out var last) || (last.Check.IsCompleted && DateTime.UtcNow - last.At > ProxyCheckStale))
        {
            _proxyChecks[proxyId] = last = (DateTime.UtcNow, CheckProxiesAsync([proxyId], cancellationToken));
        }

        return last.Check;
    }

    /// <summary>Checks every proxy and records the results.</summary>
    public async Task CheckProxiesAsync(IEnumerable<long>? proxyIds = null, CancellationToken cancellationToken = default)
    {
        if (Vault is not { IsUnlocked: true } vault)
        {
            return;
        }

        var ids = proxyIds?.ToHashSet();
        var checks = vault.ListProxies()
            .Where(p => ids is null || ids.Contains(p.Id))
            .Select(async p =>
            {
                if (vault.GetProxySettings(p.Id) is not { } settings)
                {
                    return;
                }

                var result = await ProxyHealth.CheckAsync(settings, _network, cancellationToken).ConfigureAwait(true);
                vault.RecordProxyHealth(p.Id, result.Ok, result.LatencyMs, result.Error);
            });
        await Task.WhenAll(checks).ConfigureAwait(true);
        Monitor.ProxiesChecked();
        ProxyHealthChanged?.Invoke(this, EventArgs.Empty);
    }

    public void ShowMain()
    {
        StartBackgroundWork();
        SwitchTo(new MainViewModel(this));
        CheckAutoBackup();
        Updater.CheckIfDue();
    }

    /// <summary>Main window with this account selected, and optionally a short notice.</summary>
    public void ShowMain(ulong selectSteamId, string? notice = null)
    {
        StartBackgroundWork();
        SwitchTo(new MainViewModel(this, selectSteamId, notice: notice));
        CheckAutoBackup();
    }

    /// <summary>Main window right after an account was removed, offering Undo.</summary>
    public void ShowMainAfterRemove(RemovedAccount removed, string name)
    {
        StartBackgroundWork();
        SwitchTo(new MainViewModel(this, removed: (removed, name)));
        CheckAutoBackup();
    }

    /// <summary>Main window with a short notice and no Undo (e.g. after removing the authenticator).</summary>
    public void ShowMainWithNotice(string notice)
    {
        StartBackgroundWork();
        SwitchTo(new MainViewModel(this, notice: notice));
        CheckAutoBackup();
    }

    /// <param name="notice">One line at the top, e.g. about what was just done.</param>
    /// <param name="showNotes">Start at the notes instead of the top.</param>
    public void ShowAccountDetails(ulong steamId, string? notice = null, bool showNotes = false)
        => SwitchTo(new AccountDetailsViewModel(this, steamId, notice, showNotes));

    /// <summary>Review one waiting sign-in; <paramref name="done"/> leaves after an answer, with a line about it.</summary>
    public void ShowSignInReview(ulong steamId, string accountName, SignInRequest request, bool fromQrCode, Action back, Action<string> done)
        => SwitchTo(new SignInReviewViewModel(this, steamId, accountName, request, fromQrCode, back, done));

    /// <summary>Sign another device in with its QR code; <paramref name="leave"/> gets a line about the answer, or null.</summary>
    public async Task ShowQrSignInAsync(ulong steamId, string accountName, Action<string?> leave)
    {
        using var dialog = new QrSignInViewModel(this, steamId, accountName, leave);
        await ShowDialogAsync<Views.QrSignInView, QrSignInViewModel>(dialog, lightDismiss: true).ConfigureAwait(true);
    }

    /// <summary>Adds a note of one kind, or edits <paramref name="note"/>. A click outside doesn't close it, so typed text isn't lost.</summary>
    public async Task ShowNoteDialogAsync(ulong steamId, NoteKind kind, AccountNote? note, Action saved)
    {
        using var dialog = new NoteDialogViewModel(this, steamId, kind, note, saved);
        await ShowDialogAsync<Views.NoteDialogView, NoteDialogViewModel>(dialog, lightDismiss: false).ConfigureAwait(true);
    }

    private async Task ShowDialogAsync<TView, TViewModel>(TViewModel dialog, bool lightDismiss)
        where TView : Avalonia.Controls.Control, new()
        where TViewModel : class, IDialogContext
    {
        _dialog = dialog;
        await OverlayDialog.ShowCustomAsync<TView, TViewModel, object>(
            dialog, options: new OverlayDialogOptions { CanLightDismiss = lightDismiss, CanDragMove = false, IsCloseButtonVisible = true }).ConfigureAwait(true);
        if (_dialog == dialog)
        {
            _dialog = null;
        }
    }

    public void ShowAutomation(ulong steamId, string accountName) => SwitchTo(new AutomationViewModel(this, steamId, accountName));

    /// <summary>An account's full history; Back returns to its details unless <paramref name="back"/> says otherwise.</summary>
    public void ShowHistory(ulong steamId, string accountName, Action? back = null)
        => SwitchTo(new HistoryViewModel(this, steamId, accountName, back ?? (() => ShowAccountDetails(steamId))));

    public void ShowRemoveAuthenticator(ulong steamId, GuardAfterRemoval after = GuardAfterRemoval.Email, string? typedCode = null)
        => SwitchTo(new RemoveAuthenticatorViewModel(this, steamId, after, typedCode));

    public void ShowProxies() => SwitchTo(new ProxiesViewModel(this));

    public void ShowChangeProxy(ulong steamId, string accountName, Action? done = null)
        => SwitchTo(new ChangeProxyViewModel(this, steamId, accountName, done ?? ShowMain));

    public void ShowUnlock() => SwitchTo(new UnlockViewModel(this));

    /// <summary>Opens the link wizard: a new link, or resuming an unfinished one.</summary>
    /// <param name="back">Where cancelling before anything is saved returns; the main window by default.</param>
    public void ShowLink(ulong? resumeSteamId = null, string? accountName = null, Action? back = null)
        => SwitchTo(new LinkViewModel(this, resumeSteamId, back: back) { AccountName = accountName ?? "" });

    /// <summary>Opens the link wizard in move mode: moves an existing authenticator here.</summary>
    public void ShowMoveFromPhone(Action? back = null) => SwitchTo(new LinkViewModel(this, resumeSteamId: null, move: true, back));

    public void ShowSettings() => SwitchTo(new SettingsViewModel(this));

    /// <summary>Settings with a one-line note under App password, e.g. "Password changed."</summary>
    public void ShowSettings(string? notice) => SwitchTo(new SettingsViewModel(this, notice));

    public void ShowPassword() => SwitchTo(new PasswordViewModel(this));

    /// <summary>
    /// Gives an app without a password one: the data folder is replaced by an encrypted copy, then the old plain
    /// folder is deleted. Returns the old folder's path if it couldn't be deleted.
    /// </summary>
    public async Task<string?> SetAppPasswordAsync(string password, bool remember)
    {
        var vault = Vault ?? throw new InvalidOperationException("No data is open.");
        string? kept;
        using (var copy = await Task.Run(() => VaultBackup.CreateEncryptedCopy(vault, password, AppVersion)).ConfigureAwait(true))
        {
            kept = ReplaceDataWithBackup(copy, VaultBackup.KeptFolderFor(DataFolder, DateTime.Now));
        }

        if (remember)
        {
            SetRemembered(true);
        }

        if (kept is null)
        {
            return null;
        }

        try
        {
            await Task.Run(() => Directory.Delete(kept, recursive: true)).ConfigureAwait(true);
            return null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return kept;
        }
    }

    public void ShowRemovedAccounts() => SwitchTo(new RemovedAccountsViewModel(this));

    /// <summary>Back up now; <paramref name="fromSettings"/> decides where Back returns.</summary>
    public void ShowBackup(bool fromSettings) => SwitchTo(new BackupViewModel(this, fromSettings ? ShowSettings : ShowMain));

    public void ShowRestore() => SwitchTo(new RestoreViewModel(this, ShowSettings, replace: false));

    /// <summary>Restore that replaces the data: from Unlock ("Forgot password?") or the first run.</summary>
    public void ShowRestoreReplacing(bool fromFirstRun)
        => SwitchTo(new RestoreViewModel(this, fromFirstRun ? ShowFirstRun : ShowUnlock, replace: true));

    public void ShowFirstRun() => SwitchTo(new FirstRunViewModel(this));

    /// <summary>Settings that work before the first account (network), then back to the same welcome page.</summary>
    public void ShowSetupSettings(FirstRunViewModel firstRun) => SwitchTo(new SetupSettingsViewModel(this, () => SwitchTo(firstRun)));

    public void ShowExport() => SwitchTo(new ExportViewModel(this));

    /// <summary>
    /// Puts a backup in place of the app's data and opens it, unlocked with the backup's key. The old data
    /// folder is kept aside (returned). If that fails, the old data is opened again (locked) and the error rethrown.
    /// </summary>
    public string? ReplaceDataWithBackup(OpenedBackup backup, string keptFolder)
    {
        ArgumentNullException.ThrowIfNull(backup);
        byte[]? key = backup.Vault.IsEncrypted ? backup.Vault.ExportDataKey() : null;
        try
        {
            CloseConnections();
            Vault?.Dispose();
            Vault = null;
            RememberedKey.Forget(DataFolder);
            string? kept;
            try
            {
                kept = VaultBackup.ReplaceDataFolder(backup, DataFolder, keptFolder);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                if (Vault.Exists(DataFolder))
                {
                    UseVault(Vault.Open(DataFolder));
                }

                throw;
            }

            var restored = Vault.Open(DataFolder);
            if (key is not null)
            {
                restored.TryUnlockWithKey(key);
            }

            UseVault(restored);
            return kept;
        }
        finally
        {
            if (key is not null)
            {
                System.Security.Cryptography.CryptographicOperations.ZeroMemory(key);
            }
        }
    }

    /// <summary>The app's SemVer version from the git tag (MinVer), without build metadata. Written into backups.</summary>
    public static string? AppVersion { get; } = typeof(ShellViewModel).Assembly
        .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion.Split('+')[0];

    public void ShowLogin(ulong steamId, string accountName, Action? done = null)
        => SwitchTo(new LoginViewModel(this, steamId, accountName, done ?? ShowMain));

    public void ShowAddAccount() => SwitchTo(new AddAccountViewModel(this));

    public void ShowImport(ImportSource source, Action? back = null)
        => SwitchTo(new ImportViewModel(this, source, onDone: ShowMain, onCancel: back ?? ShowMain));

    public void LockApp()
    {
        if (Vault is not { IsEncrypted: true, IsUnlocked: true })
        {
            return;
        }

        Locking?.Invoke(this, EventArgs.Empty);
        Monitor.Stop();
        SignIns.Clear();
        _historyMaintained = false;
        Vault.Lock();
        CloseConnections();
        ShowUnlock();
    }

    public void Dispose()
    {
        if (!_restartingToUpdate)
        {
            Updater.ApplyOnExit();
        }

        Updater.Dispose();
        System.Net.NetworkInformation.NetworkChange.NetworkAddressChanged -= OnNetworkChanged;
        _idleTimer.Stop();
        _autoBackupTimer.Stop();
        (CurrentPage as IDisposable)?.Dispose();
        Monitor.Dispose();
        CloseConnections();
        _background.Dispose();
        _network.Dispose();
        Vault?.Dispose();
    }

    private bool UnlockWithRememberedKey()
    {
        if (Vault is null || RememberedKey.Load(DataFolder) is not { } key)
        {
            return false;
        }

        try
        {
            if (Vault.TryUnlockWithKey(key))
            {
                return true;
            }

            // Saved for another vault that used to live in this folder.
            RememberedKey.Forget(DataFolder);
            return false;
        }
        finally
        {
            System.Security.Cryptography.CryptographicOperations.ZeroMemory(key);
        }
    }

    private static readonly TimeSpan NetworkSettles = TimeSpan.FromSeconds(3);
    private DateTime _lastIdleTick = DateTime.UtcNow;
    private bool _networkSettling;

    /// <summary>The network changed (raised on another thread, often several times in a row): try unreachable accounts again.</summary>
    private void OnNetworkChanged(object? sender, EventArgs e) => Avalonia.Threading.Dispatcher.UIThread.Post(async () =>
    {
        if (_networkSettling)
        {
            return;
        }

        _networkSettling = true;
        await Task.Delay(NetworkSettles).ConfigureAwait(true);
        _networkSettling = false;
        Monitor.RetryUnreachable();
    });

    /// <summary>A gap between ticks means the computer slept.</summary>
    private void NoticeWakingUp()
    {
        var now = DateTime.UtcNow;
        if (now - _lastIdleTick > 4 * _idleTimer.Interval)
        {
            Monitor.WokeUp();
        }

        _lastIdleTick = now;
    }

    private void LockIfIdle()
    {
        int minutes = Vault is { IsEncrypted: true, IsUnlocked: true } ? AutoLockMinutes : 0;
        if (minutes > 0 && DateTime.UtcNow - _lastActivity >= TimeSpan.FromMinutes(minutes))
        {
            LockApp();
        }
    }

    /// <summary>Confirmations are on screen on the main page while the window isn't minimized, and in the tray flyout.</summary>
    private void UpdateConfirmationChecks()
    {
        Monitor.OnScreen = (CurrentPage is MainViewModel && !_minimized) || _flyoutOpen;
        Monitor.Wake();
    }

    private void LoadNetworkOptions()
    {
        _checkInBackground = Vault?.GetSetting(BackgroundCheckKey) == "on";
        UpdateConfirmationChecks();
        ConfirmationPolicy.AcceptTradesInBulk = Vault?.GetSetting(ConfirmationPolicy.BulkTradesKey) == "on";
        ConfirmationPolicy.UndoEnabled = Vault?.GetSetting(ConfirmationPolicy.UndoKey) != "off";
        ConfirmationPolicy.RefreshSeconds = ConfirmationPolicy.ParseRefreshSeconds(Vault?.GetSetting(ConfirmationPolicy.RefreshKey));

        var options = NetworkOptions.FromSettings(
            Vault?.GetSetting(NetworkOptions.SniBypassKey),
            Vault?.GetSetting(NetworkOptions.EncryptedDnsKey));
        _network.Dispose();
        _network = new NetworkPolicy(options);
    }

    private void CloseConnections()
    {
        _background.Cancel();
        _background.Dispose();
        _background = new CancellationTokenSource();
        foreach (var entry in _connections.Values)
        {
            entry.Stop.Dispose();
            entry.Connection.Dispose();
        }

        _connections.Clear();
        _proxyChecksRunning = false;
    }

    private bool _restartingToUpdate;

    /// <summary>In-app updates.</summary>
    public Updater Updater { get; }

    /// <summary>Closes the data cleanly, then installs the downloaded update and starts the new version.</summary>
    public void RestartToUpdate()
    {
        _restartingToUpdate = true;
        Dispose();
        Updater.ApplyAndRestart();
    }

    /// <summary>Optional automatic backups.</summary>
    public AutoBackup AutoBackup { get; }

    /// <summary>
    /// Makes an automatic backup if it's on, due, and the data changed. Runs on start (after unlocking), whenever the
    /// main window is shown again (after adding, removing, or restoring accounts), and every hour.
    /// </summary>
    public void CheckAutoBackup() => _ = AutoBackup.RunIfDueAsync(AppVersion);

    /// <summary>
    /// Work that runs while unlocked: confirmation checks for the current accounts, history and note upkeep once per unlock,
    /// and proxy checks about every 15 minutes, with jitter.
    /// </summary>
    private void StartBackgroundWork()
    {
        Monitor.Sync();
        if (!_historyMaintained && Vault is { IsUnlocked: true } vault)
        {
            _historyMaintained = true;
            vault.MaintainHistory(HistoryDays);
            vault.SealPlainNotes();
        }

        if (_proxyChecksRunning)
        {
            return;
        }

        _proxyChecksRunning = true;
        var token = _background.Token;
        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(TimeSpan.FromSeconds(Random.Shared.Next(10, 40)), token).ConfigureAwait(false);
                while (true)
                {
                    await Avalonia.Threading.Dispatcher.UIThread.InvokeAsync(() => CheckProxiesAsync(cancellationToken: token));
                    await Task.Delay(ProxyCheckInterval + TimeSpan.FromSeconds(Random.Shared.Next(0, 120)), token).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                // Locked or closed.
            }
        }, token);
    }

    private void SwitchTo(ObservableObject page)
    {
        // A dialog belongs to the page under it, also when the app locks.
        _dialog?.Close();
        (CurrentPage as IDisposable)?.Dispose();
        CurrentPage = page;
    }
}
