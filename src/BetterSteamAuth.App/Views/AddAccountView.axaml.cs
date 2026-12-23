using Avalonia.Controls;
using Avalonia.Interactivity;

namespace BetterSteamAuth.App.Views;

public partial class AddAccountView : UserControl
{
    public AddAccountView()
    {
        InitializeComponent();
    }

    /// <summary>Keyboard focus starts on the first choice: arrow keys and Enter pick one, Esc goes back.</summary>
    protected override void OnLoaded(RoutedEventArgs e)
    {
        base.OnLoaded(e);
        FirstChoice.Focus();
    }
}
