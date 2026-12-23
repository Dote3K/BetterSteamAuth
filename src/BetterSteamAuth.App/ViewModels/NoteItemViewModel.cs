using System.Globalization;
using System.Text;
using BetterSteamAuth.App.Resources;
using BetterSteamAuth.App.Services;
using BetterSteamAuth.Core.Guard;
using BetterSteamAuth.Storage;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace BetterSteamAuth.App.ViewModels;

/// <summary>One note in Account details. A password stays hidden until asked for; a 2FA note shows its current code.</summary>
public sealed partial class NoteItemViewModel : ObservableObject
{
    private const int RevealSeconds = 30;
    private const int CollapsedLines = 2;
    private const string Mask = "••••••••";

    private static readonly CompositeFormat SecondsLeftFormat = CompositeFormat.Parse(Strings.SecondsLeftFormat);

    private readonly IPlatformServices _platform;
    private readonly Func<AccountNote, Task> _edit;
    private readonly Action<AccountNote> _delete;
    private readonly AccountNote _note;
    private readonly TotpKey? _key;
    private int _revealLeft;

    public NoteItemViewModel(AccountNote note, IPlatformServices platform, long now, Func<AccountNote, Task> edit, Action<AccountNote> delete)
    {
        _note = note;
        _platform = platform;
        _edit = edit;
        _delete = delete;
        _key = note.Kind == NoteKind.Totp ? TotpKey.TryParse(note.Value, out _) : null;
        Tick(now);
    }

    public string Title => string.IsNullOrWhiteSpace(_note.Title) ? KindName(_note.Kind) : _note.Title;

    public bool IsShortText => _note.Kind == NoteKind.ShortText;

    public bool IsLongText => _note.Kind == NoteKind.LongText;

    public bool IsPassword => _note.Kind == NoteKind.Password;

    public bool IsTotp => _note.Kind == NoteKind.Totp;

    /// <summary>The value of a text note; passwords and keys never get here.</summary>
    public string Text => IsShortText || IsLongText ? _note.Value : "";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(MaxLines))]
    public partial bool IsExpanded { get; private set; }

    /// <summary>0 shows the whole text.</summary>
    public int MaxLines => IsExpanded ? 0 : CollapsedLines;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(PasswordText), nameof(RevealLabel))]
    public partial bool IsRevealed { get; private set; }

    public string PasswordText => IsPassword && IsRevealed ? _note.Value : Mask;

    public string RevealLabel => IsRevealed ? Strings.Hide : Strings.Show;

    [ObservableProperty] public partial string Code { get; private set; } = "";
    [ObservableProperty] public partial string SecondsLeftText { get; private set; } = "";
    [ObservableProperty] public partial string CopyLabel { get; private set; } = Strings.Copy;
    [ObservableProperty] public partial bool IsConfirmingDelete { get; private set; }

    public static string KindName(NoteKind kind) => kind switch
    {
        NoteKind.ShortText => Strings.NoteShortText,
        NoteKind.Password => Strings.Password,
        NoteKind.Totp => Strings.NoteTotp,
        _ => Strings.NoteLongText,
    };

    /// <summary>"482 913", "1234 5678".</summary>
    public static string GroupCode(string code)
    {
        int first = (code.Length + 1) / 2;
        return $"{code[..first]} {code[first..]}";
    }

    /// <summary>Called every second by the page.</summary>
    public void Tick(long now)
    {
        if (_key is not null)
        {
            Code = GroupCode(_key.CodeAt(now));
            SecondsLeftText = string.Format(CultureInfo.CurrentCulture, SecondsLeftFormat, _key.SecondsLeft(now));
        }

        if (IsRevealed && --_revealLeft <= 0)
        {
            IsRevealed = false;
        }
    }

    [RelayCommand]
    private void ToggleExpand() => IsExpanded = !IsExpanded;

    [RelayCommand]
    private void ToggleReveal()
    {
        IsRevealed = !IsRevealed;
        _revealLeft = RevealSeconds;
    }

    [RelayCommand]
    private async Task CopyAsync()
    {
        if (IsPassword)
        {
            await _platform.CopySecretAsync(_note.Value).ConfigureAwait(true);
        }
        else
        {
            await _platform.CopyTextAsync(IsTotp ? Code.Replace(" ", "", StringComparison.Ordinal) : _note.Value).ConfigureAwait(true);
        }

        CopyLabel = Strings.Copied;
        await Task.Delay(1200).ConfigureAwait(true);
        CopyLabel = Strings.Copy;
    }

    [RelayCommand]
    private Task EditAsync() => _edit(_note);

    [RelayCommand]
    private void AskDelete() => IsConfirmingDelete = true;

    [RelayCommand]
    private void CancelDelete() => IsConfirmingDelete = false;

    [RelayCommand]
    private void Delete() => _delete(_note);
}
