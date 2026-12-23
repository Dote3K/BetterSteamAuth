namespace BetterSteamAuth.App.Services;

/// <summary>An image's pixels: 4 bytes each (blue, green, red, alpha), rows without padding.</summary>
public sealed record ImagePixels(byte[] Bgra, int Width, int Height);

/// <summary>Window-level services view models need: clipboard and file pickers.</summary>
public interface IPlatformServices
{
    Task CopyTextAsync(string text);

    /// <summary>Copies a password: kept out of the clipboard history, and cleared after 30 seconds if it's still there.</summary>
    Task CopySecretAsync(string text);

    /// <summary>The image on the clipboard, or null when there is none.</summary>
    Task<ImagePixels?> ReadClipboardImageAsync();

    Task OpenUriAsync(Uri uri);

    Task<string?> PickFolderAsync(string title);

    Task<IReadOnlyList<string>> PickMaFilesAsync(string title);

    /// <summary>Asks for one <c>.bsabackup</c> file; null when cancelled.</summary>
    Task<string?> PickBackupAsync(string title);

    /// <summary>Asks where to save a file; null when cancelled.</summary>
    Task<string?> SaveFileAsync(string title, string suggestedName);

    /// <summary>Opens the file's folder with the file selected.</summary>
    void RevealFile(string path);
}
