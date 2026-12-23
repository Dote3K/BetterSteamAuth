using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using BetterSteamAuth.App.ViewModels;

namespace BetterSteamAuth.App.Views;

public partial class AccountDetailsView : UserControl
{
    public AccountDetailsView()
    {
        InitializeComponent();
    }

    /// <summary>"Notes" in the account's right-click menu opens the page at its notes.</summary>
    protected override void OnLoaded(RoutedEventArgs e)
    {
        base.OnLoaded(e);
        if (DataContext is AccountDetailsViewModel { ShowNotes: true } && Scroller.Content is Visual content
            && NotesSection.TranslatePoint(default, content) is { } position)
        {
            Scroller.Offset = new Vector(0, position.Y);
        }
    }
}
