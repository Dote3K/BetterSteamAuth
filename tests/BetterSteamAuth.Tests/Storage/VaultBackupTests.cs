using BetterSteamAuth.Core.Accounts;
using BetterSteamAuth.Core.Security;
using BetterSteamAuth.Storage;

namespace BetterSteamAuth.Tests.Storage;

public sealed class VaultBackupTests : IDisposable
{
    private static readonly KdfParameters FastKdf = new(MemoryKiB: 1024, Iterations: 1, Parallelism: 1);
    private const ulong First = 76561198000000001;
    private const ulong Second = 76561198000000002;

    private readonly string _root = Path.Combine(Path.GetTempPath(), "bsa-tests", Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        Directory.Delete(_root, recursive: true);
    }

    [Fact]
    public void A_backup_restores_into_another_app_adding_only_missing_accounts()
    {
        string backup = Path.Combine(_root, "test" + VaultBackup.Extension);
        using (var source = Vault.Create(Path.Combine(_root, "source"), "old-pw", FastKdf))
        {
            source.AddProxies([new ProxySettings(ProxyScheme.Http, "10.0.0.2", 8080, "fake-user", "fake-proxy-pw")]);
            long proxyId = source.ListProxies().Single().Id;
            source.Add(NewMaFile(First, "first", "aaa="), proxyId);
            source.Add(NewMaFile(Second, "second", "bbb="));
            source.SetAccountGroup(First, "farm-1");
            source.AddNote(First, NoteKind.Password, "Email", "fake-email-password");
            source.SetSteamPassword(First, "fake-steam-password");
            source.Remove(Second);

            var manifest = VaultBackup.Create(source, backup, newPassword: null, appVersion: "test");
            Assert.Equal((1, true), (manifest.Accounts, manifest.Encrypted));
        }

        using var target = Vault.Create(Path.Combine(_root, "target"), "new-pw", FastKdf);
        target.Add(NewMaFile(Second, "second-here", "ccc="));
        using var opened = VaultBackup.Open(backup);
        Assert.Throws<WrongPasswordException>(() => opened.Vault.Unlock("new-pw"));
        opened.Vault.Unlock("old-pw");

        Assert.Equal(1, target.MergeFrom(opened.Vault));
        Assert.Equal("aaa=", target.Load(First).SharedSecret);
        Assert.Equal("ccc=", target.Load(Second).SharedSecret);
        var entry = target.ListAccounts().Single(a => a.SteamId == First);
        Assert.Equal("farm-1", target.GetGroupName(entry.GroupId));
        Assert.Equal((NoteKind.Password, "Email", "fake-email-password"), target.ListNotes(First).Select(n => (n.Kind, n.Title, n.Value)).Single());
        Assert.Equal("fake-proxy-pw", target.GetProxySettings(entry.ProxyId!.Value)?.Password);
        Assert.Equal("fake-steam-password", target.GetSteamPassword(First));
    }

    [Fact]
    public void A_backup_of_an_app_without_a_password_can_be_protected_with_a_new_one()
    {
        string backup = Path.Combine(_root, "plain" + VaultBackup.Extension);
        using (var source = Vault.Create(Path.Combine(_root, "source"), password: null))
        {
            source.Add(NewMaFile(First, "first", "aaa="));
            Assert.True(VaultBackup.Create(source, backup, "backup-pw", appVersion: null, FastKdf).Encrypted);
        }

        using var opened = VaultBackup.Open(backup);
        Assert.True(opened.Vault.IsEncrypted);
        Assert.Throws<VaultLockedException>(() => opened.Vault.Load(First));
        opened.Vault.Unlock("backup-pw");
        Assert.Equal("aaa=", opened.Vault.Load(First).SharedSecret);
    }

    [Fact]
    public void Replacing_the_data_keeps_the_old_folder_and_opens_the_backup()
    {
        string data = Path.Combine(_root, "data");
        string backup = Path.Combine(_root, "replace" + VaultBackup.Extension);
        using (var source = Vault.Create(Path.Combine(_root, "source"), "backup-pw", FastKdf))
        {
            source.Add(NewMaFile(First, "first", "aaa="));
            VaultBackup.Create(source, backup, newPassword: null, appVersion: null);
        }

        using (var current = Vault.Create(data, "forgotten-pw", FastKdf))
        {
            current.Add(NewMaFile(Second, "second", "bbb="));
        }

        string keptFolder = VaultBackup.KeptFolderFor(data, new DateTime(2026, 11, 16, 15, 30, 0));
        using (var opened = VaultBackup.Open(backup))
        {
            Assert.Equal(keptFolder, VaultBackup.ReplaceDataFolder(opened, data, keptFolder));
        }

        Assert.True(File.Exists(Path.Combine(keptFolder, "76561198000000002.maFile")));
        using var restored = Vault.Open(data);
        restored.Unlock("backup-pw");
        Assert.Equal([First], restored.ListAccounts().Select(a => a.SteamId));
    }

    [Fact]
    public void SDA_export_reads_back_with_the_passkey_and_never_overwrites_a_manifest()
    {
        using var source = Vault.Create(Path.Combine(_root, "source"), "pw", FastKdf);
        source.Add(NewMaFile(First, "first", "aaa="));
        source.Add(NewMaFile(Second, "second", "bbb="));
        string export = Path.Combine(_root, "export");

        string sda = SdaExporter.Export(source, [First], export, "fake-passkey");
        Assert.Throws<SdaFolderNotEmptyException>(() => SdaExporter.Export(source, [Second], export, null));

        using var other = Vault.Create(Path.Combine(_root, "other"), password: null);
        Assert.Throws<WrongPasswordException>(() => SdaImporter.ReadFolder(sda, "wrong", other));
        var read = SdaImporter.ReadFolder(sda, "fake-passkey", other).Single();
        Assert.Equal((ImportStatus.Ready, "aaa=", (ulong?)First), (read.Status, read.MaFile?.SharedSecret, read.SteamId));
    }

    [Fact]
    public void The_fingerprint_ignores_access_tokens_and_backup_settings_but_not_real_changes()
    {
        using var vault = Vault.Create(Path.Combine(_root, "source"), "pw", FastKdf);
        var maFile = NewMaFile(First, "first", "aaa=");
        vault.Add(maFile);
        string before = vault.ComputeFingerprint();

        maFile.Session!.AccessToken = "fake-new-access-token";
        vault.Save(maFile);
        vault.SetSetting("backup.last_auto_at", "123");
        Assert.Equal(before, vault.ComputeFingerprint());

        vault.AddNote(First, NoteKind.ShortText, "", "changed");
        Assert.NotEqual(before, vault.ComputeFingerprint());
    }

    // Settings → Set a password: the data folder is replaced by an encrypted copy, so no plain secret survives in it
    // (not in maFiles, their .bak copies, or the database).
    [Fact]
    public void Setting_a_password_replaces_the_data_with_an_encrypted_copy()
    {
        const string Secret = "ZmFrZS1zaGFyZWQtc2VjcmV0LTEyMzQ=";
        const string ProxyPassword = "fake-proxy-pw";
        string data = Path.Combine(_root, "data");
        OpenedBackup copy;
        using (var plain = Vault.Create(data, password: null))
        {
            plain.AddProxies([new ProxySettings(ProxyScheme.Http, "10.0.0.2", 8080, "fake-user", ProxyPassword)]);
            long proxyId = plain.ListProxies().Single().Id;
            plain.Add(NewMaFile(First, "first", Secret), proxyId);
            plain.Save(NewMaFile(First, "first", Secret)); // leaves a plain .bak of the previous version

            copy = VaultBackup.CreateEncryptedCopy(plain, "new-pw", "test", FastKdf);
        }

        using (copy)
        {
            Assert.True(copy.Vault.IsUnlocked);
            copy.Vault.Dispose();
            Assert.NotNull(VaultBackup.ReplaceDataFolder(copy, data, data + ".old"));
        }

        using var reopened = Vault.Open(data);
        Assert.True(reopened.IsEncrypted);
        Assert.False(reopened.IsUnlocked);
        reopened.Unlock("new-pw");
        Assert.Equal(Secret, reopened.Load(First).SharedSecret);
        Assert.Equal(ProxyPassword, reopened.GetProxySettings(reopened.ListProxies().Single().Id)!.Password);

        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        foreach (string file in Directory.GetFiles(data, "*", SearchOption.AllDirectories))
        {
            string text = System.Text.Encoding.Latin1.GetString(File.ReadAllBytes(file));
            Assert.DoesNotContain(Secret, text, StringComparison.Ordinal);
            Assert.DoesNotContain(ProxyPassword, text, StringComparison.Ordinal);
        }
    }

    private static MaFile NewMaFile(ulong steamId, string name, string sharedSecret)
        => new() { AccountName = name, SharedSecret = sharedSecret, Session = new MaFileSession { SteamId = steamId } };
}
