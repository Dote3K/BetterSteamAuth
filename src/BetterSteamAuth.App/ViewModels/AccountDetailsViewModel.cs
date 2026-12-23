using System.Collections.ObjectModel;
using System.Globalization;
using System.Text;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using BetterSteamAuth.App.Resources;
using BetterSteamAuth.Core.Accounts;
using BetterSteamAuth.Core.Guard;
using BetterSteamAuth.Steam;
using BetterSteamAuth.Storage;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace BetterSteamAuth.App.ViewModels;

/// <summary>Everything about one account that the main window leaves out.</summary>
public sealed partial class AccountDetailsViewModel : ObservableObject, IDisposable
{
    private const int RevealSeconds = 30;
    private const int CopyNextThreshold = 5;
    private const int ExpiringDays = 14;
    private const int RecentHistoryCount = 5;

    private static readonly CompositeFormat ExpiresInFormat = CompositeFormat.Parse(Strings.ExpiresInFormat);

    private static readonly CompositeFormat SecondsLeftFormat = CompositeFormat.Parse(Strings.SecondsLeftFormat);
    private static readonly CompositeFormat ValidUntilFormat = CompositeFormat.Parse(Strings.SessionValidUntilFormat);
    private static readonly CompositeFormat LatencyFormat = CompositeFormat.Parse(Strings.LatencyFormat);
    private static readonly CompositeFormat HidesInFormat = CompositeFormat.Parse(Strings.HidesInFormat);
    private static readonly CompositeFormat RemoveTitleFormat = CompositeFormat.Parse(Strings.RemoveAccountTitleFormat);
    private static readonly CompositeFormat DeviceFormat = CompositeFormat.Parse(Strings.DeviceFormat);

    private readonly ShellViewModel _shell;
    private readonly Vault _vault;
    private readonly ulong _steamId;
    private readonly MaFile _maFile;
    private readonly AccountConnection _connection;
    private readonly DispatcherTimer _timer;
    private readonly CancellationTokenSource _cts = new();
    private long? _proxyId;
    private int _revealLeft;
    private int _saveCountdown = -1;
    private bool _loading = true;

    public AccountDetailsViewModel(ShellViewModel shell, ulong steamId, string? notice = null, bool showNotes = false)
    {
        _shell = shell;
        _vault = shell.Vault ?? throw new InvalidOperationException("No vault is open.");
        _steamId = steamId;
        _maFile = _vault.Load(steamId);
        _connection = shell.ConnectionFor(steamId);
        var entry = _vault.ListAccounts().Single(a => a.SteamId == steamId);

        Name = _maFile.AccountName ?? steamId.ToString(CultureInfo.InvariantCulture);
        SteamIdText = steamId.ToString(CultureInfo.InvariantCulture);
        DeviceId = _maFile.DeviceId ?? "";
        FileName = entry.FileName;
        HasRevocationCode = !string.IsNullOrEmpty(_maFile.RevocationCode);

        // An unfinished link isn't active on Steam yet; the link wizard's Fix or Cancel handles it.
        CanRemoveAuthenticator = _maFile.FullyEnrolled || _vault.GetDeviceProfile(steamId) is null;
        Groups = _vault.ListGroups();
        GroupName = _vault.GetGroupName(entry.GroupId) ?? "";
        DeviceText = _vault.GetDeviceProfile(steamId) is { } profile
            ? string.Format(CultureInfo.CurrentCulture, DeviceFormat, profile.FriendlyName, profile.AndroidVersion)
            : Strings.FromImportedMaFile;

        UpdateSession();
        UpdateConnection();
        AutomationText = AutomationViewModel.Summary(
            shell.Monitor.AutomationFor(steamId), shell.Monitor.ChecksInBackground(shell.Monitor.AutomationFor(steamId)));
        var history = _vault.ListHistory(steamId, RecentHistoryCount + 1);
        RecentHistory = [.. history.Take(RecentHistoryCount).Select(e => new HistoryItemViewModel(e))];
        HasMoreHistory = history.Count > RecentHistoryCount;
        Notice = notice;
        ShowNotes = showNotes;
        LoadNotes();
        _loading = false;

        _timer = new DispatcherTimer(TimeSpan.FromSeconds(1), DispatcherPriority.Normal, (_, _) => Tick());
        Tick();
        _timer.Start();
        shell.ProxyHealthChanged += OnProxyHealthChanged;
        _ = LoadAvatarAsync();
    }

    // Header
    public string Name { get; }

    [ObservableProperty] public partial Bitmap? Avatar { get; private set; }
    [ObservableProperty] public partial string Code { get; private set; } = "";
    [ObservableProperty] public partial string SecondsLeftText { get; private set; } = "";
    [ObservableProperty] public partial string CopyLabel { get; private set; } = Strings.Copy;

    public bool HasGroupLine => !string.IsNullOrWhiteSpace(GroupName);

    // Sign-in
    [ObservableProperty] public partial string SessionStatus { get; private set; } = "";
    [ObservableProperty] public partial bool SessionProblem { get; private set; }

    /// <summary>Muted second line: when the session ends.</summary>
    [ObservableProperty] public partial string? SessionDetail { get; private set; }

    /// <summary>Under 14 days left: the second line is a warning.</summary>
    [ObservableProperty] public partial bool SessionExpiring { get; private set; }

    [ObservableProperty] public partial bool HasSavedPassword { get; private set; }
    [ObservableProperty] public partial string AutoSignInText { get; private set; } = "";
    [ObservableProperty] public partial string? AutoSignInHint { get; private set; }

    // Connection
    [ObservableProperty] public partial string ProxyText { get; private set; } = "";
    [ObservableProperty] public partial bool HasProxy { get; private set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowProxyHealth))]
    public partial string? ProxyHealth { get; private set; }

    public bool ShowProxyHealth => ProxyHealth is not null && !IsTesting;
    [ObservableProperty] public partial bool ProxyDead { get; private set; }

    /// <summary>The last error, shown on hover.</summary>
    [ObservableProperty] public partial string? ProxyError { get; private set; }
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowProxyHealth))]
    public partial bool IsTesting { get; private set; }

    // Steam Guard
    public bool HasRevocationCode { get; }

    /// <summary>"Off", the switched-on types, or "Paused: not checked in the background".</summary>
    public string AutomationText { get; }

    [RelayCommand]
    private void EditAutomation() => _shell.ShowAutomation(_steamId, Name);

    // History
    public IReadOnlyList<HistoryItemViewModel> RecentHistory { get; }

    public bool HasHistory => RecentHistory.Count > 0;

    public bool HasMoreHistory { get; }

    [RelayCommand]
    private void ShowAllHistory() => _shell.ShowHistory(_steamId, Name);

    public bool CanRemoveAuthenticator { get; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsRevocationHidden), nameof(ShowMaskedCode))]
    public partial string? RevealedCode { get; private set; }

    public bool IsRevocationHidden => RevealedCode is null && !IsAskingPassword;

    public bool ShowMaskedCode => HasRevocationCode && IsRevocationHidden;

    public bool ShowNoCode => !HasRevocationCode;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsRevocationHidden), nameof(ShowMaskedCode))]
    public partial bool IsAskingPassword { get; private set; }

    [ObservableProperty] public partial string RevealPassword { get; set; } = "";
    [ObservableProperty] public partial string? RevealError { get; private set; }
    [ObservableProperty] public partial bool IsVerifying { get; private set; }
    [ObservableProperty] public partial string HidesInText { get; private set; } = "";

    // Organize
    public IReadOnlyList<string> Groups { get; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasGroupLine))]
    public partial string GroupName { get; set; }

    // Notes
    public ObservableCollection<NoteItemViewModel> Notes { get; } = [];

    public bool HasNotes => Notes.Count > 0;

    /// <summary>Opened for its notes: the page starts scrolled to them.</summary>
    public bool ShowNotes { get; }

    // Advanced
    public string SteamIdText { get; }

    public string DeviceText { get; }

    public string DeviceId { get; }

    public string DeviceIdShort => DeviceId.Length > 20 ? DeviceId[..20] + "…" : DeviceId;

    public string FileName { get; }

    // Remove
    [ObservableProperty] public partial bool IsConfirmingRemove { get; private set; }
    [ObservableProperty] public partial bool SavedForRemove { get; set; }
    [ObservableProperty] public partial string? RemoveError { get; private set; }

    public string RemoveTitle => string.Format(CultureInfo.CurrentCulture, RemoveTitleFormat, Name);

    /// <summary>One line at the top about what was just done, e.g. an export or an answered sign-in.</summary>
    [ObservableProperty] public partial string? Notice { get; private set; }

    partial void OnRevealPasswordChanged(string value) => RevealError = null;

    partial void OnSavedForRemoveChanged(bool value) => RemoveError = null;

    // The group saves shortly after typing stops.
    partial void OnGroupNameChanged(string value) => ScheduleSave();

    public void Dispose()
    {
        SaveOrganize();
        _timer.Stop();
        _shell.ProxyHealthChanged -= OnProxyHealthChanged;
        _cts.Cancel();
        _cts.Dispose();
    }

    [RelayCommand]
    private Task AddNoteAsync(NoteKind kind) => _shell.ShowNoteDialogAsync(_steamId, kind, note: null, saved: LoadNotes);

    private void LoadNotes()
    {
        Notes.Clear();
        foreach (var note in _vault.ListNotes(_steamId))
        {
            Notes.Add(new NoteItemViewModel(
                note, _shell.Platform, _connection.Clock.Now,
                edit: n => _shell.ShowNoteDialogAsync(_steamId, n.Kind, n, LoadNotes),
                delete: n =>
                {
                    _vault.DeleteNote(n.Id);
                    LoadNotes();
                }));
        }

        OnPropertyChanged(nameof(HasNotes));
    }

    [RelayCommand]
    private void Back() => _shell.ShowMain(_steamId);

    [RelayCommand]
    private async Task CopyCodeAsync()
    {
        string code = SteamGuardCode.SecondsRemaining(_connection.Clock.Now) <= CopyNextThreshold
            ? SteamGuardCode.Generate(_maFile.SharedSecret!, _connection.Clock.Now + SteamGuardCode.PeriodSeconds)
            : Code;
        await _shell.Platform.CopyTextAsync(code).ConfigureAwait(true);
        CopyLabel = Strings.Copied;
        await Task.Delay(1200).ConfigureAwait(true);
        CopyLabel = Strings.Copy;
    }

    [RelayCommand]
    private void Relogin() => _shell.ShowLogin(_steamId, Name, () => _shell.ShowAccountDetails(_steamId));

    [RelayCommand]
    private Task QrSignInAsync() => _shell.ShowQrSignInAsync(_steamId, Name, notice => _shell.ShowAccountDetails(_steamId, notice));

    [RelayCommand]
    private void ChangeProxy() => _shell.ShowChangeProxy(_steamId, Name, () => _shell.ShowAccountDetails(_steamId));

    [RelayCommand]
    private async Task TestProxyAsync()
    {
        if (_proxyId is not { } id)
        {
            return;
        }

        IsTesting = true;
        try
        {
            await _shell.CheckProxiesAsync([id]).ConfigureAwait(true);
        }
        finally
        {
            IsTesting = false;
        }
    }

    [RelayCommand]
    private void Reveal()
    {
        if (!HasRevocationCode)
        {
            return;
        }

        if (_vault.IsEncrypted)
        {
            RevealPassword = "";
            IsAskingPassword = true;
            return;
        }

        ShowRevocationCode();
    }

    [RelayCommand]
    private async Task ConfirmRevealAsync()
    {
        if (IsVerifying || string.IsNullOrEmpty(RevealPassword))
        {
            return;
        }

        IsVerifying = true;
        string password = RevealPassword;
        bool ok = await Task.Run(() => _vault.VerifyPassword(password)).ConfigureAwait(true);
        IsVerifying = false;
        if (!ok)
        {
            RevealError = Strings.WrongPassword;
            return;
        }

        RevealPassword = "";
        IsAskingPassword = false;
        ShowRevocationCode();
    }

    [RelayCommand]
    private void CancelReveal()
    {
        RevealPassword = "";
        IsAskingPassword = false;
    }

    [RelayCommand]
    private void HideRevocationCode()
    {
        RevealedCode = null;
        _revealLeft = 0;
    }

    [RelayCommand]
    private Task CopyRevocationCodeAsync()
        => RevealedCode is { } code ? _shell.Platform.CopyTextAsync(code) : Task.CompletedTask;

    [RelayCommand]
    private Task CopySteamIdAsync() => _shell.Platform.CopyTextAsync(SteamIdText);

    [RelayCommand]
    private Task CopyDeviceIdAsync() => _shell.Platform.CopyTextAsync(DeviceId);

    [RelayCommand]
    private void ShowInFolder() => _shell.Platform.RevealFile(Path.Combine(_vault.Folder, FileName));

    /// <summary>Saves a plain (unencrypted) maFile that works in SDA and ASF.</summary>
    [RelayCommand]
    private async Task ExportAsync()
    {
        string? path = await _shell.Platform.SaveFileAsync(Strings.ExportMaFile, FileName).ConfigureAwait(true);
        if (path is null)
        {
            return;
        }

        try
        {
            await File.WriteAllTextAsync(path, _vault.Load(_steamId).ToJson()).ConfigureAwait(true);
            Notice = Strings.ExportedPlain;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Notice = Strings.ExportFileFailed;
        }
    }

    [RelayCommand]
    private void RemoveAuthenticator() => _shell.ShowRemoveAuthenticator(_steamId);

    [RelayCommand]
    private void AskRemove()
    {
        SavedForRemove = false;
        RemoveError = null;
        IsConfirmingRemove = true;
    }

    [RelayCommand]
    private void CancelRemove() => IsConfirmingRemove = false;

    [RelayCommand]
    private void ConfirmRemove()
    {
        if (!SavedForRemove)
        {
            RemoveError = Strings.RemoveNeedsCheck;
            return;
        }

        _saveCountdown = -1;
        var removed = _vault.Remove(_steamId);
        _shell.ResetConnection(_steamId);
        _shell.ShowMainAfterRemove(removed, Name);
    }

    private void Tick()
    {
        long now = _connection.Clock.Now;
        if (_maFile.SharedSecret is { } secret)
        {
            Code = SteamGuardCode.Generate(secret, now);
        }

        SecondsLeftText = string.Format(CultureInfo.CurrentCulture, SecondsLeftFormat, SteamGuardCode.SecondsRemaining(now));

        foreach (var note in Notes)
        {
            note.Tick(now);
        }

        if (RevealedCode is not null && --_revealLeft <= 0)
        {
            RevealedCode = null;
        }
        else if (RevealedCode is not null)
        {
            HidesInText = string.Format(CultureInfo.CurrentCulture, HidesInFormat, _revealLeft);
        }

        if (_saveCountdown > 0 && --_saveCountdown == 0)
        {
            SaveOrganize();
        }
    }

    private void ShowRevocationCode()
    {
        _revealLeft = RevealSeconds;
        RevealedCode = _maFile.RevocationCode;
        HidesInText = string.Format(CultureInfo.CurrentCulture, HidesInFormat, _revealLeft);
    }

    private void ScheduleSave()
    {
        if (!_loading)
        {
            _saveCountdown = 2;
        }
    }

    private void SaveOrganize()
    {
        if (_saveCountdown < 0 || !_vault.Contains(_steamId))
        {
            return;
        }

        _saveCountdown = -1;
        _vault.SetAccountGroup(_steamId, GroupName);
    }

    private void UpdateSession()
    {
        var expiry = WebSession.GetExpiry(_maFile.Session?.RefreshToken);
        UpdateAutoSignIn();
        if (expiry is null)
        {
            SessionStatus = Strings.NotSignedIn;
            SessionProblem = true;
            SessionDetail = null;
            return;
        }

        bool expired = expiry <= DateTimeOffset.UtcNow;
        SessionStatus = expired ? Strings.SessionExpired : Strings.SignedInRenews;
        SessionProblem = expired;
        int days = Math.Max(0, (int)(expiry.Value - DateTimeOffset.UtcNow).TotalDays);
        SessionExpiring = !expired && days < ExpiringDays;
        SessionDetail = expired ? null
            : SessionExpiring ? string.Format(CultureInfo.CurrentCulture, ExpiresInFormat, days)
            : string.Format(CultureInfo.CurrentCulture, ValidUntilFormat, expiry.Value.ToLocalTime().ToString("MMM d, yyyy", CultureInfo.CurrentCulture), days);
    }

    private void UpdateAutoSignIn()
    {
        HasSavedPassword = _vault.HasSteamPassword(_steamId);
        AutoSignInText = !HasSavedPassword ? Strings.AutoSignInOff
            : _shell.IsAutoSignInPaused(_steamId) ? Strings.AutoSignInStopped
            : Strings.AutoSignInOn;
        AutoSignInHint = HasSavedPassword || !_vault.CanSaveSteamPasswords ? null : Strings.AutoSignInHowTo;
    }

    [RelayCommand]
    private void ForgetPassword()
    {
        _vault.SetSteamPassword(_steamId, null);
        UpdateAutoSignIn();
    }

    private void UpdateConnection()
    {
        _proxyId = _vault.GetAccountProxyId(_steamId);
        var proxy = _proxyId is { } id ? _vault.ListProxies().FirstOrDefault(p => p.Id == id) : null;
        HasProxy = proxy is not null;
        ProxyText = proxy?.Address ?? Strings.DirectConnection;
        ProxyDead = proxy?.Status == ProxyStatus.Dead;
        ProxyError = ProxyDead ? proxy!.LastError : null;
        ProxyHealth = proxy switch
        {
            null => null,
            { Status: ProxyStatus.Dead } => Strings.NotResponding,
            { LatencyMs: { } ms } => string.Format(CultureInfo.CurrentCulture, LatencyFormat, ms),
            _ => Strings.NotCheckedYet,
        };
    }

    private void OnProxyHealthChanged(object? sender, EventArgs e) => UpdateConnection();

    private async Task LoadAvatarAsync()
    {
#if DEBUG
        if (Environment.GetEnvironmentVariable("BSA_SAMPLE_CONFIRMATIONS") == "1")
        {
            return;
        }
#endif
        try
        {
            var profile = await TradeOffers.GetProfileAsync(_connection, _steamId, _cts.Token).ConfigureAwait(true);
            byte[]? bytes = await TradeOffers.GetImageAsync(_connection, profile.AvatarUrl, _cts.Token).ConfigureAwait(true);
            if (bytes is not null)
            {
                using var stream = new MemoryStream(bytes);
                Avatar = new Bitmap(stream);
            }
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or System.Xml.XmlException
                                       or ArgumentException or InvalidOperationException or NotSupportedException)
        {
            // The placeholder stays.
        }
    }
}
