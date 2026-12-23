using Avalonia;
using BetterSteamAuth.App.ViewModels;
using BetterSteamAuth.App.Views;

namespace BetterSteamAuth.App.Services;

/// <summary>Opens and closes the small window at the tray icon, and keeps an answer going that was given just before it closed.</summary>
public sealed class TrayFlyout : IDisposable
{
    private readonly ShellViewModel _shell;
    private readonly Func<PixelRect?> _iconPlace;
    private readonly Func<bool> _isPointerOnIcon;
    private TrayFlyoutViewModel? _content;
    private TrayFlyoutWindow? _window;
    private DateTime _closedByIcon;

    /// <param name="iconPlace">Where the tray icon is on the screen.</param>
    /// <param name="isPointerOnIcon">Whether the pointer is over it.</param>
    public TrayFlyout(ShellViewModel shell, Func<PixelRect?> iconPlace, Func<bool> isPointerOnIcon)
    {
        ArgumentNullException.ThrowIfNull(shell);
        _shell = shell;
        _iconPlace = iconPlace;
        _isPointerOnIcon = isPointerOnIcon;
        shell.Locking += OnLocking;
    }

    /// <summary>The icon was clicked.</summary>
    public void Toggle()
    {
        // The press already closed the flyout, because the taskbar took the focus; the release must not open it again.
        bool justClosed = DateTime.UtcNow - _closedByIcon < TimeSpan.FromSeconds(1);
        _closedByIcon = default;
        if (_window is not null)
        {
            _window.Close();
        }
        else if (_shell.Vault is null)
        {
            // Nothing set up yet.
            _shell.BringToFront?.Invoke();
        }
        else if (!justClosed)
        {
            Open();
        }
    }

    public void Dispose()
    {
        _shell.Locking -= OnLocking;
        Drop();
    }

    private void Open()
    {
        if (_content is not { IsBusy: true })
        {
            _content?.Dispose();
            _content = new TrayFlyoutViewModel(_shell);
        }

        var content = _content;
        var window = _window = new TrayFlyoutWindow { DataContext = content };
        void OnCloseRequested(object? sender, EventArgs e) => window.Close();
        content.CloseRequested += OnCloseRequested;
        window.Input += (_, _) => _shell.NoteActivity();
        window.Closed += (_, _) =>
        {
            content.CloseRequested -= OnCloseRequested;
            content.Closed();
            _window = null;
            _closedByIcon = _isPointerOnIcon() ? DateTime.UtcNow : default;
            _shell.SetFlyoutOpen(false);
            if (!content.IsBusy && _content == content)
            {
                Drop();
            }
        };

        _shell.NoteActivity();
        content.Opened();
        window.ShowAt(_iconPlace(), content.AccountCount);
        _shell.SetFlyoutOpen(true);
    }

    /// <summary>Locking closes it and drops answers still in their undo time, as everywhere.</summary>
    private void OnLocking(object? sender, EventArgs e) => Drop();

    private void Drop()
    {
        var content = _content;
        _content = null;
        _window?.Close();
        content?.Dispose();
    }
}
