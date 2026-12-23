using Avalonia.Threading;
using BetterSteamAuth.App.Resources;
using BetterSteamAuth.Core.Guard;
using BetterSteamAuth.Steam;
using BetterSteamAuth.Storage;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Irihi.Avalonia.Shared.Contracts;

namespace BetterSteamAuth.App.ViewModels;

/// <summary>A small dialog that adds a note of one kind, or edits one. A stored 2FA key is never shown again, only replaced.</summary>
public sealed partial class NoteDialogViewModel : ObservableObject, IDialogContext, IDisposable
{
    private readonly ShellViewModel _shell;
    private readonly Vault _vault;
    private readonly ulong _steamId;
    private readonly NoteKind _kind;
    private readonly AccountNote? _note;
    private readonly Action _saved;
    private readonly DispatcherTimer? _timer;
    private readonly CancellationTokenSource _cts = new();
    private TotpKey? _key;

    /// <param name="note">The note to edit, or null to add one.</param>
    /// <param name="saved">Called after saving, before the dialog closes.</param>
    public NoteDialogViewModel(ShellViewModel shell, ulong steamId, NoteKind kind, AccountNote? note, Action saved)
    {
        _shell = shell;
        _vault = shell.Vault ?? throw new InvalidOperationException("No vault is open.");
        _steamId = steamId;
        _kind = kind;
        _note = note;
        _saved = saved;
        NeedsPassword = AccountNote.NeedsAppPassword(kind) && !_vault.CanSaveSecretNotes;
        Title = note?.Title ?? "";
        Value = IsTotp ? "" : note?.Value ?? "";
        if (IsTotp)
        {
            _timer = new DispatcherTimer(TimeSpan.FromSeconds(1), DispatcherPriority.Normal, (_, _) => UpdateCode());
            _timer.Start();
        }
    }

    public event EventHandler<object?>? RequestClose;

    public string Heading => NoteItemViewModel.KindName(_kind);

    /// <summary>Password and 2FA notes can't be saved without an app password; the dialog only offers to set one.</summary>
    public bool NeedsPassword { get; }

    public bool CanEdit => !NeedsPassword;

    public bool IsShortText => _kind == NoteKind.ShortText;

    public bool IsLongText => _kind == NoteKind.LongText;

    public bool IsPassword => _kind == NoteKind.Password;

    public bool IsTotp => _kind == NoteKind.Totp;

    public bool IsNew => _note is null;

    public string ValueLabel => _kind switch
    {
        NoteKind.Password => Strings.Password,
        NoteKind.Totp => Strings.NoteKeyLabel,
        _ => Strings.NoteText,
    };

    public string? KeyHint => IsNew ? null : Strings.NoteKeyKeep;

    [ObservableProperty] public partial string Title { get; set; }
    [ObservableProperty] public partial string Value { get; set; }
    [ObservableProperty] public partial string? Error { get; private set; }

    /// <summary>The code the typed key makes now, to compare with the site.</summary>
    [ObservableProperty] public partial string? Code { get; private set; }

    partial void OnValueChanged(string value)
    {
        Error = null;
        if (IsTotp)
        {
            _key = TotpKey.TryParse(value, out _);
            UpdateCode();
        }
    }

    [RelayCommand]
    public void Close() => RequestClose?.Invoke(this, null);

    [RelayCommand]
    private void SetPassword() => _shell.ShowPassword();

    [RelayCommand]
    private void Save()
    {
        string title = Title;
        string value = Value;
        if (IsTotp && _note is not null && string.IsNullOrWhiteSpace(value))
        {
            value = _note.Value;
        }
        else if (string.IsNullOrWhiteSpace(value))
        {
            Error = Strings.NoteEmpty;
            return;
        }
        else if (IsTotp)
        {
            if (TotpKey.TryParse(value, out var error) is not { } key)
            {
                Error = error == TotpKeyError.Unsupported ? Strings.NoteKeyUnsupported : Strings.NoteKeyInvalid;
                return;
            }

            value = key.ToLink();
            title = string.IsNullOrWhiteSpace(title) ? key.Label ?? "" : title;
        }

        if (_note is null)
        {
            _vault.AddNote(_steamId, _kind, title, value);
        }
        else
        {
            _vault.UpdateNote(_note with { Title = title, Value = value });
        }

        _saved();
        Close();
    }

    /// <summary>Reads the setup QR code from a copied screenshot into the key field.</summary>
    [RelayCommand]
    private async Task PasteImageAsync()
    {
        var token = _cts.Token;
        Error = null;
        if (await _shell.Platform.ReadClipboardImageAsync().ConfigureAwait(true) is not { } image)
        {
            Error = Strings.QrNoImage;
            return;
        }

        var texts = await Task.Run(() => QrImage.ReadTexts(image.Bgra, image.Width, image.Height), CancellationToken.None).ConfigureAwait(true);
        if (token.IsCancellationRequested)
        {
            return;
        }

        var links = texts.Where(t => t.StartsWith("otpauth://", StringComparison.OrdinalIgnoreCase)).ToList();
        if (links.Count != 1)
        {
            Error = links.Count == 0 ? Strings.NoteQrNotFound : Strings.QrSeveral;
            return;
        }

        if (TotpKey.TryParse(links[0], out var error) is not { } key)
        {
            Error = error == TotpKeyError.Unsupported ? Strings.NoteKeyUnsupported : Strings.NoteKeyInvalid;
            return;
        }

        Value = links[0];
        if (string.IsNullOrWhiteSpace(Title))
        {
            Title = key.Label ?? "";
        }
    }

    public void Dispose()
    {
        _timer?.Stop();
        _cts.Cancel();
        _cts.Dispose();
    }

    private void UpdateCode()
        => Code = _key is null ? null : NoteItemViewModel.GroupCode(_key.CodeAt(_shell.ConnectionFor(_steamId).Clock.Now));
}
