using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace BetterSteamAuth.App.ViewModels;

/// <summary>Every way to add an account, one click each. Cancelling a flow at its start comes back here.</summary>
public sealed partial class AddAccountViewModel(ShellViewModel shell) : ObservableObject
{
    [RelayCommand]
    private void Back() => shell.ShowMain();

    [RelayCommand]
    private void ImportFromSda() => shell.ShowImport(ImportSource.SdaFolder, shell.ShowAddAccount);

    [RelayCommand]
    private void ImportMaFiles() => shell.ShowImport(ImportSource.MaFiles, shell.ShowAddAccount);

    [RelayCommand]
    private void LinkNew() => shell.ShowLink(back: shell.ShowAddAccount);

    [RelayCommand]
    private void MoveFromPhone() => shell.ShowMoveFromPhone(shell.ShowAddAccount);
}
