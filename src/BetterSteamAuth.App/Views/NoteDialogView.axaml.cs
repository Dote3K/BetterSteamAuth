using Avalonia.Controls;
using Avalonia.Interactivity;
using BetterSteamAuth.App.ViewModels;

namespace BetterSteamAuth.App.Views;

public partial class NoteDialogView : UserControl
{
    public NoteDialogView()
    {
        InitializeComponent();
    }

    /// <summary>A new note starts at its title, an existing one at its value.</summary>
    protected override void OnLoaded(RoutedEventArgs e)
    {
        base.OnLoaded(e);
        var box = DataContext is NoteDialogViewModel { IsNew: false }
            ? new[] { ShortBox, LongBox, PasswordBox, KeyBox }.FirstOrDefault(b => b.IsEffectivelyVisible)
            : TitleBox;
        box?.Focus();
    }
}
