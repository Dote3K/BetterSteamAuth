using Avalonia.Controls;
using Avalonia.Interactivity;

namespace BetterSteamAuth.App.Views;

public partial class QrSignInView : UserControl
{
    public QrSignInView()
    {
        InitializeComponent();
    }

    /// <summary>Keyboard focus starts on Paste image, so Ctrl+V and Esc work right away.</summary>
    protected override void OnLoaded(RoutedEventArgs e)
    {
        base.OnLoaded(e);
        PasteButton.Focus();
    }
}
