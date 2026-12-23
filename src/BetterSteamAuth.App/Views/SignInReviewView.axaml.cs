using Avalonia.Controls;
using Avalonia.Interactivity;

namespace BetterSteamAuth.App.Views;

public partial class SignInReviewView : UserControl
{
    public SignInReviewView()
    {
        InitializeComponent();
    }

    /// <summary>Keyboard focus starts on Back, so Esc works and a stray Enter never answers.</summary>
    protected override void OnLoaded(RoutedEventArgs e)
    {
        base.OnLoaded(e);
        BackButton.Focus();
    }
}
