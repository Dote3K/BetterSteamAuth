using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Input.Platform;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Platform.Storage;
using BetterSteamAuth.App.Services;
using BetterSteamAuth.App.ViewModels;

namespace BetterSteamAuth.App;

public partial class MainWindow : Window, IPlatformServices
{
    private static readonly FilePickerFileType MaFileType = new("maFile") { Patterns = ["*.maFile"] };
    private static readonly FilePickerFileType BackupFileType = new("BetterSteamAuth backup") { Patterns = ["*" + Storage.VaultBackup.Extension] };

    private static readonly TimeSpan SecretClipboardTime = TimeSpan.FromSeconds(30);

    // Windows reads these next to the text: skip clipboard managers, the clipboard history, and sync to other devices.
    private static readonly DataFormat<byte[]> ExcludeFromMonitors = DataFormat.CreateBytesPlatformFormat("ExcludeClipboardContentFromMonitorProcessing");
    private static readonly DataFormat<byte[]> IncludeInHistory = DataFormat.CreateBytesPlatformFormat("CanIncludeInClipboardHistory");
    private static readonly DataFormat<byte[]> UploadToCloud = DataFormat.CreateBytesPlatformFormat("CanUploadToCloudClipboard");

    private int _secretCopies;

    public MainWindow()
    {
        InitializeComponent();

        // Any input counts as activity for auto-lock, even when a control handles it.
        AddHandler(KeyDownEvent, OnInput, RoutingStrategies.Tunnel, handledEventsToo: true);
        AddHandler(PointerPressedEvent, OnInput, RoutingStrategies.Tunnel, handledEventsToo: true);
        AddHandler(PointerMovedEvent, OnInput, RoutingStrategies.Tunnel, handledEventsToo: true);
        AddHandler(PointerWheelChangedEvent, OnInput, RoutingStrategies.Tunnel, handledEventsToo: true);
    }

    private void OnInput(object? sender, RoutedEventArgs e) => (DataContext as ShellViewModel)?.NoteActivity();

    /// <summary>With Keep running in the tray on, closing the window hides it; quitting and Windows shutting down still close.</summary>
    protected override void OnClosing(WindowClosingEventArgs e)
    {
        ArgumentNullException.ThrowIfNull(e);
        if (e.CloseReason == WindowCloseReason.WindowClosing && DataContext is ShellViewModel { KeepInTray: true } shell)
        {
            e.Cancel = true;
            Hide();
            shell.HiddenToTray();
        }

        base.OnClosing(e);
    }

    /// <summary>Back from the tray or minimized, in front.</summary>
    public void ShowFromTray()
    {
        Show();
        if (WindowState == WindowState.Minimized)
        {
            WindowState = WindowState.Normal;
        }

        Activate();
        (DataContext as ShellViewModel)?.SetMinimized(false);
    }

    protected override void OnPropertyChanged(Avalonia.AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == WindowStateProperty)
        {
            // Confirmation checks pause while minimized.
            (DataContext as ShellViewModel)?.SetMinimized(WindowState == WindowState.Minimized);
        }
    }

    /// <summary>Another app can hold the Windows clipboard for a moment, so a failed call is tried a few more times.</summary>
    private async Task<T?> UseClipboardAsync<T>(Func<IClipboard, Task<T>> use)
    {
        if (Clipboard is not { } clipboard)
        {
            return default;
        }

        for (int attempt = 1; ; attempt++)
        {
            try
            {
                return await use(clipboard);
            }
            catch (System.Runtime.InteropServices.COMException) when (attempt < 5)
            {
                await Task.Delay(50 * attempt);
            }
        }
    }

    public Task CopyTextAsync(string text) => UseClipboardAsync(async clipboard =>
    {
        await clipboard.SetTextAsync(text);
        return true;
    });

    public async Task CopySecretAsync(string text)
    {
        await UseClipboardAsync(async clipboard =>
        {
            var item = DataTransferItem.CreateText(text);
            if (OperatingSystem.IsWindows())
            {
                item.Set(ExcludeFromMonitors, [1]);
                item.Set(IncludeInHistory, new byte[4]);
                item.Set(UploadToCloud, new byte[4]);
            }

            var data = new DataTransfer();
            data.Add(item);
            await clipboard.SetDataAsync(data);
            return true;
        });
        _ = ClearSecretLaterAsync(text, ++_secretCopies);
    }

    /// <summary>Clears a copied password, unless something else (or a newer password) was copied since.</summary>
    private async Task ClearSecretLaterAsync(string text, int copy)
    {
        await Task.Delay(SecretClipboardTime);
        if (copy != _secretCopies)
        {
            return;
        }

        try
        {
            await UseClipboardAsync(async clipboard =>
            {
                if (await clipboard.TryGetTextAsync() == text)
                {
                    await clipboard.ClearAsync();
                }

                return true;
            });
        }
        catch (System.Runtime.InteropServices.COMException)
        {
            // Another app keeps the clipboard busy, so it has most likely replaced the text already.
        }
    }

    public Task<ImagePixels?> ReadClipboardImageAsync() => UseClipboardAsync(async clipboard =>
    {
        using var bitmap = await clipboard.TryGetBitmapAsync();
        return bitmap is null ? null : ReadPixels(bitmap);
    });

    private static ImagePixels ReadPixels(Bitmap bitmap)
    {
        var size = bitmap.PixelSize;
        using var copy = new WriteableBitmap(size, bitmap.Dpi, PixelFormat.Bgra8888, AlphaFormat.Opaque);
        using var buffer = copy.Lock();
        bitmap.CopyPixels(buffer);

        int stride = size.Width * 4;
        byte[] pixels = new byte[stride * size.Height];
        for (int row = 0; row < size.Height; row++)
        {
            System.Runtime.InteropServices.Marshal.Copy(buffer.Address + (row * buffer.RowBytes), pixels, row * stride, stride);
        }

        return new ImagePixels(pixels, size.Width, size.Height);
    }

    public Task OpenUriAsync(Uri uri) => Launcher.LaunchUriAsync(uri);

    public async Task<string?> PickFolderAsync(string title)
    {
        var folders = await StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions { Title = title });
        return folders.Count > 0 ? folders[0].TryGetLocalPath() : null;
    }

    public async Task<string?> SaveFileAsync(string title, string suggestedName)
    {
        var file = await StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
        {
            Title = title,
            SuggestedFileName = suggestedName,
            FileTypeChoices = [suggestedName.EndsWith(Storage.VaultBackup.Extension, StringComparison.OrdinalIgnoreCase) ? BackupFileType : MaFileType],
        });
        return file?.TryGetLocalPath();
    }

    public async Task<string?> PickBackupAsync(string title)
    {
        var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = title,
            FileTypeFilter = [BackupFileType, FilePickerFileTypes.All],
        });
        return files.Count > 0 ? files[0].TryGetLocalPath() : null;
    }

    public void RevealFile(string path)
    {
        if (OperatingSystem.IsWindows())
        {
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("explorer.exe", $"/select,\"{path}\"") { UseShellExecute = false });
        }
        else
        {
            _ = Launcher.LaunchUriAsync(new Uri(Path.GetDirectoryName(path)!));
        }
    }

    public async Task<IReadOnlyList<string>> PickMaFilesAsync(string title)
    {
        var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = title,
            AllowMultiple = true,
            FileTypeFilter = [MaFileType, FilePickerFileTypes.All],
        });
        return files.Select(f => f.TryGetLocalPath()).OfType<string>().ToList();
    }
}
