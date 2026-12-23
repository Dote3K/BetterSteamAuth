using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using BetterSteamAuth.App.ViewModels;

namespace BetterSteamAuth.App.Views;

public partial class TrayFlyoutWindow : Window
{
    private const double LockedHeight = 64;
    private const double LeastHeight = 380;
    private const double MostHeight = 480;

    /// <summary>One account's row, and everything around the list.</summary>
    private const double RowHeight = 48;
    private const double AroundRows = 102;

    /// <summary>Space to the taskbar and the screen's edge.</summary>
    private const double Gap = 8;

    private bool _closing;

    public TrayFlyoutWindow()
    {
        InitializeComponent();

        // Any input counts as activity for auto-lock, even when a control handles it.
        AddHandler(KeyDownEvent, OnKey, RoutingStrategies.Tunnel, handledEventsToo: true);
        AddHandler(PointerPressedEvent, OnInput, RoutingStrategies.Tunnel, handledEventsToo: true);
        AddHandler(PointerMovedEvent, OnInput, RoutingStrategies.Tunnel, handledEventsToo: true);
        AddHandler(PointerWheelChangedEvent, OnInput, RoutingStrategies.Tunnel, handledEventsToo: true);
        Closing += (_, _) => _closing = true;
        Deactivated += (_, _) =>
        {
            if (!_closing)
            {
                Close();
            }
        };
    }

    /// <summary>Raised for any key or pointer input.</summary>
    public event EventHandler? Input;

    private TrayFlyoutViewModel? Flyout => DataContext as TrayFlyoutViewModel;

    /// <summary>Opens beside the tray icon, on the icon's screen and clear of the taskbar on whichever side it is.</summary>
    public void ShowAt(PixelRect? icon, int accounts)
    {
        Height = Flyout is { IsLocked: true } ? LockedHeight : Math.Clamp((accounts * RowHeight) + AroundRows, LeastHeight, MostHeight);
        var place = icon is { } at ? Screens.ScreenFromPoint(at.Center) : null;
        if ((place ?? Screens.Primary) is { } screen)
        {
            var area = screen.WorkingArea;
            int width = (int)(Width * screen.Scaling);
            int height = (int)(Height * screen.Scaling);
            int gap = (int)(Gap * screen.Scaling);
            var near = icon?.Center ?? area.BottomRight;
            Position = new PixelPoint(
                Math.Clamp(near.X - (width / 2), area.X + gap, Math.Max(area.X + gap, area.Right - width - gap)),
                near.Y > area.Center.Y ? area.Bottom - height - gap : area.Y + gap);
        }

        Show();
        Activate();
        Search.Focus();
    }

    private void OnInput(object? sender, RoutedEventArgs e) => Input?.Invoke(this, EventArgs.Empty);

    private void OnKey(object? sender, KeyEventArgs e)
    {
        Input?.Invoke(this, EventArgs.Empty);
        if (e.Key == Key.Escape)
        {
            e.Handled = true;
            Close();
        }
        else if (Flyout is { IsLocked: false, ShowCodes: true } content && e.Source is Visual source && (source == Search || Search.IsVisualAncestorOf(source)))
        {
            // The search box keeps the focus; these act on the list.
            switch (e.Key)
            {
                case Key.Down:
                    content.MoveSelection(1);
                    e.Handled = true;
                    break;
                case Key.Up:
                    content.MoveSelection(-1);
                    e.Handled = true;
                    break;
                case Key.Enter:
                    content.CopyCommand.Execute(null);
                    e.Handled = true;
                    break;
            }
        }
    }

    private void OnAccountTapped(object? sender, TappedEventArgs e)
    {
        // Only on a row, not on the empty space below.
        if ((e.Source as Visual)?.FindAncestorOfType<ListBoxItem>(includeSelf: true)?.DataContext is AccountItemViewModel account)
        {
            Flyout?.CopyCommand.Execute(account);
        }
    }
}
