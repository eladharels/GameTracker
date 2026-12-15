-- A per-account save-backup quota an administrator can change (ROADMAP AG-6).
--
-- No row means the default (services/saves.js#DEFAULT_QUOTA_BYTES, 5 GB). Its own table,
-- not a column on `users`: every column there is one more thing an admin listing or a
-- `SELECT *` can put on the wire, and the quota belongs to the saves feature, not to the
-- account record. Cascades with the account.
--
-- Additive only: the previous release never reads it and keeps applying the default.
CREATE TABLE IF NOT EXISTS save_quotas (
  user_id     INTEGER PRIMARY KEY REFERENCES users(id) ON DELETE CASCADE ON UPDATE CASCADE,
  -- 0 is allowed: "no new backups for this account", the existing ones stay.
  -- 1 TiB is a bound against a typo, not a promise the disk holds it.
  quota_bytes BIGINT NOT NULL CHECK (quota_bytes >= 0 AND quota_bytes <= 1099511627776),
  updated_at  TIMESTAMPTZ NOT NULL DEFAULT now()
);

-- Retention (services/saves.js#applyRetention) asks "does an open command name this
-- backup?" for every backup it prunes, and migration 011's trigger and the FK's SET NULL
-- each look agent_commands up by backup_id too. agent_commands is history and is never
-- trimmed, so give that lookup an index.
CREATE INDEX IF NOT EXISTS idx_agent_commands_backup ON agent_commands(backup_id);
