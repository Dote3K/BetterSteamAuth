using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using BetterSteamAuth.Core.Security;
using Dapper;
using Microsoft.Data.Sqlite;

namespace BetterSteamAuth.Storage;

public enum NoteKind
{
    ShortText,
    LongText,
    Password,

    /// <summary>A TOTP key; <see cref="AccountNote.Value"/> is its <c>otpauth://</c> link.</summary>
    Totp,
}

/// <summary>One note of an account. <paramref name="Title"/> may be empty.</summary>
public sealed record AccountNote(long Id, ulong SteamId, NoteKind Kind, string Title, string Value)
{
    /// <summary>Passwords and 2FA keys are only stored encrypted, so they need an app password.</summary>
    public bool IsSecret => NeedsAppPassword(Kind);

    public static bool NeedsAppPassword(NoteKind kind) => kind is NoteKind.Password or NoteKind.Totp;

    // The generated ToString would print the value.
    public override string ToString() => string.Create(CultureInfo.InvariantCulture, $"{Kind} note {Id}");
}

/// <summary>Notes. With an app password, the title and value are sealed together with the data key.</summary>
public sealed partial class Vault
{
    /// <summary>Saving a password or 2FA note needs an app password.</summary>
    public bool CanSaveSecretNotes => IsEncrypted;

    /// <summary>An account's notes, oldest first. Needs the vault unlocked.</summary>
    public IReadOnlyList<AccountNote> ListNotes(ulong steamId)
    {
        using var connection = _db.Open();
        return connection.Query<NoteRow>(
                "SELECT id AS Id, kind AS Kind, body AS Body, body_enc AS Secret, body_nonce AS Nonce " +
                "FROM account_notes WHERE steam_id = @id ORDER BY id", new { id = (long)steamId })
            .Select(r => ReadNote(steamId, r))
            .ToList();
    }

    /// <summary>Adds a note and returns its ID.</summary>
    public long AddNote(ulong steamId, NoteKind kind, string title, string value)
    {
        var (body, secret, nonce) = SealNote(steamId, kind, title, value);
        using var connection = _db.Open();
        return connection.ExecuteScalar<long>(
            "INSERT INTO account_notes(steam_id, kind, body, body_enc, body_nonce, created_at, updated_at) " +
            "VALUES (@id, @kind, @body, @secret, @nonce, @now, @now); SELECT last_insert_rowid();",
            new { id = (long)steamId, kind = KindText(kind), body, secret, nonce, now = DateTimeOffset.UtcNow.ToUnixTimeSeconds() });
    }

    /// <summary>Saves a changed title or value. A note's kind never changes.</summary>
    public void UpdateNote(AccountNote note)
    {
        ArgumentNullException.ThrowIfNull(note);
        var (body, secret, nonce) = SealNote(note.SteamId, note.Kind, note.Title, note.Value);
        using var connection = _db.Open();
        connection.Execute(
            "UPDATE account_notes SET body = @body, body_enc = @secret, body_nonce = @nonce, updated_at = @now WHERE id = @Id AND steam_id = @steamId",
            new { body, secret, nonce, now = DateTimeOffset.UtcNow.ToUnixTimeSeconds(), note.Id, steamId = (long)note.SteamId });
    }

    public void DeleteNote(long id)
    {
        using var connection = _db.Open();
        connection.Execute("DELETE FROM account_notes WHERE id = @id", new { id });
    }

    /// <summary>Encrypts notes an older version kept in plain text. Run at unlock; does nothing without an app password.</summary>
    public void SealPlainNotes()
    {
        if (!IsEncrypted || !IsUnlocked)
        {
            return;
        }

        using var connection = _db.Open();
        var plain = connection.Query<(long Id, long SteamId, string Kind, string Body)>(
            "SELECT id, steam_id, kind, body FROM account_notes WHERE body IS NOT NULL").ToList();
        if (plain.Count == 0)
        {
            return;
        }

        using var tx = connection.BeginTransaction();
        foreach (var row in plain)
        {
            var (nonce, secret) = SealBody((ulong)row.SteamId, row.Kind, Encoding.UTF8.GetBytes(row.Body));
            connection.Execute(
                "UPDATE account_notes SET body = NULL, body_enc = @secret, body_nonce = @nonce WHERE id = @id",
                new { secret, nonce, id = row.Id }, tx);
        }

        tx.Commit();
    }

    /// <summary>
    /// How many password and 2FA notes <see cref="MergeFrom"/> would leave behind because this app has no password.
    /// </summary>
    public int CountNotesLeftOut(Vault source)
    {
        ArgumentNullException.ThrowIfNull(source);
        return CanSaveSecretNotes
            ? 0
            : source.ListAccounts().Where(a => !Contains(a.SteamId)).Sum(a => source.ListNotes(a.SteamId).Count(n => n.IsSecret));
    }

    /// <summary>Copies notes from another vault, skipping ones already here (the account was removed from this app before).</summary>
    private void MergeNotes(Vault source, ulong steamId)
    {
        var here = ListNotes(steamId).Select(n => (n.Kind, n.Title, n.Value)).ToHashSet();
        foreach (var note in source.ListNotes(steamId))
        {
            if ((!note.IsSecret || CanSaveSecretNotes) && here.Add((note.Kind, note.Title, note.Value)))
            {
                AddNote(steamId, note.Kind, note.Title, note.Value);
            }
        }
    }

    /// <summary>Deletes the notes of accounts that are neither in the app nor restorable.</summary>
    private static void DeleteOrphanNotes(SqliteConnection connection)
        => connection.Execute(
            "DELETE FROM account_notes WHERE steam_id NOT IN (SELECT steam_id FROM accounts) " +
            "AND steam_id NOT IN (SELECT steam_id FROM removed_accounts)");

    private (string? Body, byte[]? Secret, byte[]? Nonce) SealNote(ulong steamId, NoteKind kind, string title, string value)
    {
        if (AccountNote.NeedsAppPassword(kind) && !CanSaveSecretNotes)
        {
            throw new InvalidOperationException("Password and 2FA notes can only be saved when the app has a password.");
        }

        var body = new NoteBody(title.Trim(), value);
        if (!IsEncrypted)
        {
            return (JsonSerializer.Serialize(body, NoteJson), null, null);
        }

        var (nonce, secret) = SealBody(steamId, KindText(kind), JsonSerializer.SerializeToUtf8Bytes(body, NoteJson));
        return (null, secret, nonce);
    }

    private (byte[] Nonce, byte[] Secret) SealBody(ulong steamId, string kind, byte[] plain)
    {
        try
        {
            return VaultCrypto.Seal(RequireKey(), plain, NoteAad(steamId, kind));
        }
        finally
        {
            CryptographicOperations.ZeroMemory(plain);
        }
    }

    private AccountNote ReadNote(ulong steamId, NoteRow row)
    {
        NoteBody? body;
        if (row.Body is not null)
        {
            body = JsonSerializer.Deserialize<NoteBody>(row.Body, NoteJson);
        }
        else
        {
            byte[] plain = VaultCrypto.Open(RequireKey(), row.Nonce!, row.Secret!, NoteAad(steamId, row.Kind));
            body = JsonSerializer.Deserialize<NoteBody>(plain, NoteJson);
            CryptographicOperations.ZeroMemory(plain);
        }

        return new AccountNote(row.Id, steamId, ParseKind(row.Kind), body?.Title ?? "", body?.Value ?? "");
    }

    private static byte[] NoteAad(ulong steamId, string kind)
        => Encoding.UTF8.GetBytes(string.Create(CultureInfo.InvariantCulture, $"account-note:{steamId}:{kind}"));

    private static string KindText(NoteKind kind) => kind switch
    {
        NoteKind.ShortText => "short",
        NoteKind.LongText => "long",
        NoteKind.Password => "password",
        NoteKind.Totp => "totp",
        _ => throw new ArgumentOutOfRangeException(nameof(kind)),
    };

    private static NoteKind ParseKind(string text) => text switch
    {
        "short" => NoteKind.ShortText,
        "password" => NoteKind.Password,
        "totp" => NoteKind.Totp,
        _ => NoteKind.LongText,
    };

    private static readonly JsonSerializerOptions NoteJson = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };

    private sealed record NoteBody(string Title, string Value);

    private sealed class NoteRow
    {
        public long Id { get; init; }

        public string Kind { get; init; } = "";

        public string? Body { get; init; }

        public byte[]? Secret { get; init; }

        public byte[]? Nonce { get; init; }
    }
}
