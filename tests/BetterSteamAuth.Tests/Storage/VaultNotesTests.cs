using System.Text;
using BetterSteamAuth.Core.Accounts;
using BetterSteamAuth.Core.Security;
using BetterSteamAuth.Storage;
using Dapper;
using Microsoft.Data.Sqlite;

namespace BetterSteamAuth.Tests.Storage;

public sealed class VaultNotesTests : IDisposable
{
    private const ulong First = 76561198000000001;
    private const ulong Second = 76561198000000002;
    private static readonly KdfParameters FastKdf = new(MemoryKiB: 1024, Iterations: 1, Parallelism: 1);
    private readonly string _root = Path.Combine(Path.GetTempPath(), "bsa-tests", Guid.NewGuid().ToString("N"));

    private string Folder => Path.Combine(_root, "vault");

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        Directory.Delete(_root, recursive: true);
    }

    [Fact]
    public void With_a_password_titles_and_values_are_encrypted_and_need_an_unlock()
    {
        using (var vault = Vault.Create(Folder, "pw", FastKdf))
        {
            vault.Add(FakeMaFile(First));
            vault.AddNote(First, NoteKind.ShortText, "fake-title", "fake-plain-value");
            long id = vault.AddNote(First, NoteKind.Password, "Email", "fake-old-password");
            vault.UpdateNote(vault.ListNotes(First).Single(n => n.Id == id) with { Value = "fake-new-password" });
        }

        Assert.All(["fake-title", "fake-plain-value", "fake-old-password", "fake-new-password"], text => Assert.False(FileContains(text)));

        using var reopened = Vault.Open(Folder);
        Assert.Throws<VaultLockedException>(() => reopened.ListNotes(First));
        reopened.Unlock("pw");
        Assert.Equal(["fake-plain-value", "fake-new-password"], reopened.ListNotes(First).Select(n => n.Value));

        reopened.DeleteNote(reopened.ListNotes(First)[0].Id);
        Assert.Equal((NoteKind.Password, "Email"), reopened.ListNotes(First).Select(n => (n.Kind, n.Title)).Single());
    }

    [Fact]
    public void Without_a_password_only_text_notes_can_be_saved()
    {
        using var vault = Vault.Create(Folder, password: null);
        vault.Add(FakeMaFile(First));
        vault.AddNote(First, NoteKind.LongText, "", "bought in 2024");

        Assert.Throws<InvalidOperationException>(() => vault.AddNote(First, NoteKind.Password, "", "fake"));
        Assert.Throws<InvalidOperationException>(() => vault.AddNote(First, NoteKind.Totp, "", "fake"));
        Assert.Equal("bought in 2024", vault.ListNotes(First).Single().Value);
    }

    // The single note of versions before 1.5, for an account in the app and a removed one.
    [Fact]
    public void The_old_note_is_carried_over_and_encrypted_at_unlock()
    {
        using (var vault = Vault.Create(Folder, "pw", FastKdf))
        {
            vault.Add(FakeMaFile(First));
            vault.Add(FakeMaFile(Second));
            vault.Remove(Second);
        }

        SqliteConnection.ClearAllPools();
        using (var connection = new SqliteConnection($"Data Source={Path.Combine(Folder, "vault.db")};Pooling=False"))
        {
            connection.Execute(
                "DROP TABLE account_notes; ALTER TABLE accounts ADD COLUMN note TEXT; ALTER TABLE removed_accounts ADD COLUMN note TEXT; " +
                "UPDATE accounts SET note = 'fake \"old\" note'; UPDATE removed_accounts SET note = 'fake removed note'; PRAGMA user_version = 5;");
        }

        using (var vault = Vault.Open(Folder))
        {
            vault.Unlock("pw");
            vault.SealPlainNotes();
            Assert.Equal((NoteKind.LongText, "Note", "fake \"old\" note"), vault.ListNotes(First).Select(n => (n.Kind, n.Title, n.Value)).Single());
            vault.RestoreRemoved(vault.ListRemoved().Single());
            Assert.Equal("fake removed note", vault.ListNotes(Second).Single().Value);
        }

        Assert.False(FileContains("old\\\" note"));
        Assert.False(FileContains("\"old\" note"));
        Assert.False(FileContains("removed note"));
    }

    [Fact]
    public void Deleting_a_removed_account_for_good_deletes_its_notes()
    {
        using var vault = Vault.Create(Folder, password: null);
        vault.Add(FakeMaFile(First));
        vault.Add(FakeMaFile(Second));
        vault.AddNote(First, NoteKind.ShortText, "", "kept");
        vault.AddNote(Second, NoteKind.ShortText, "", "gone");
        vault.Remove(Second);
        Assert.Single(vault.ListNotes(Second));

        vault.DeleteRemoved(vault.ListRemoved().Single());

        Assert.Empty(vault.ListNotes(Second));
        Assert.Single(vault.ListNotes(First));
    }

    [Fact]
    public void Restoring_into_an_app_without_a_password_leaves_out_secret_notes_and_says_how_many()
    {
        using var source = Vault.Create(Path.Combine(_root, "source"), "pw", FastKdf);
        source.Add(FakeMaFile(First));
        source.AddNote(First, NoteKind.ShortText, "Email", "fake@example.com");
        source.AddNote(First, NoteKind.Password, "Email", "fake-password");
        source.AddNote(First, NoteKind.Totp, "Email", "fake-key");

        using var target = Vault.Create(Folder, password: null);
        Assert.Equal(2, target.CountNotesLeftOut(source));
        target.MergeFrom(source);
        Assert.Equal("fake@example.com", target.ListNotes(First).Single().Value);

        // Removed here and restored from the backup again: no second copy.
        target.Remove(First);
        target.MergeFrom(source);
        Assert.Single(target.ListNotes(First));
    }

    /// <summary>The text appears anywhere in the closed database file, free space included.</summary>
    private bool FileContains(string text)
    {
        SqliteConnection.ClearAllPools();
        return Directory.GetFiles(Folder, "vault.db*").Any(f => File.ReadAllBytes(f).AsSpan().IndexOf(Encoding.UTF8.GetBytes(text)) >= 0);
    }

    private static MaFile FakeMaFile(ulong steamId) => new()
    {
        AccountName = "acc_01",
        SharedSecret = "bTvsR2DJ3XG8ZXOoMZ4LXsbbOAI=",
        Session = new MaFileSession { SteamId = steamId },
    };
}
