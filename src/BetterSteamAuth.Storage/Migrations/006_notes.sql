-- Several notes per account. They survive removing the account (Restore brings them back), like its history.
CREATE TABLE account_notes (
  id         INTEGER PRIMARY KEY,
  steam_id   INTEGER NOT NULL,
  kind       TEXT NOT NULL,  -- short | long | password | totp
  body       TEXT,           -- JSON {title, value}; only in vaults without a password
  body_enc   BLOB,           -- the same, sealed with the data key
  body_nonce BLOB,
  created_at INTEGER NOT NULL,
  updated_at INTEGER NOT NULL
);
CREATE INDEX ix_notes_account ON account_notes(steam_id);

-- The single plain note becomes the first one, for removed accounts too. A vault with a password seals it at the next unlock.
INSERT INTO account_notes(steam_id, kind, body, created_at, updated_at)
  SELECT steam_id, 'long', json_object('title', 'Note', 'value', note), strftime('%s', 'now'), strftime('%s', 'now')
  FROM (SELECT steam_id, note FROM accounts UNION SELECT steam_id, note FROM removed_accounts)
  WHERE trim(coalesce(note, '')) <> '';
ALTER TABLE accounts DROP COLUMN note;
ALTER TABLE removed_accounts DROP COLUMN note;
