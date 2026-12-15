-- Keep a finished restore's history when its backup is deleted, and let the owner cancel a
-- command (ROADMAP AG-2b part 3 follow-ups, Architect).
--
-- Before: agent_commands.backup_id was ON DELETE CASCADE, so deleting a backup erased the
-- record that it had once been restored. Now:
--   - a FINISHED restore keeps its row, with backup_id set to NULL (its game_key stays);
--   - an OPEN restore (pending or claimed) naming the deleted backup is FAILED by a trigger,
--     with error_code 'backup_deleted', before the foreign key nulls it. A trigger rather
--     than service code, so the PREVIOUS release, which deletes the backup directly, keeps
--     working on this schema after a rollback (CLAUDE.md: every migration must leave the
--     previous release able to run).
-- The CHECK relaxes only for finished rows: a pending or claimed restore still must name a
-- backup, and nothing but a restore may name one.

DO $$
DECLARE c record;
BEGIN
  FOR c IN
    SELECT conname FROM pg_constraint
     WHERE conrelid = 'agent_commands'::regclass
       AND (pg_get_constraintdef(oid) LIKE '%backup_id%')
       AND contype IN ('c', 'f')
  LOOP
    EXECUTE format('ALTER TABLE agent_commands DROP CONSTRAINT %I', c.conname);
  END LOOP;
END $$;

ALTER TABLE agent_commands
  ADD CONSTRAINT agent_commands_backup_id_fkey
    FOREIGN KEY (backup_id) REFERENCES save_backups(id) ON DELETE SET NULL,
  ADD CONSTRAINT agent_commands_restore_names_backup
    CHECK (kind <> 'restore' OR backup_id IS NOT NULL OR state IN ('succeeded', 'failed')),
  ADD CONSTRAINT agent_commands_only_restore_names_backup
    CHECK (kind = 'restore' OR backup_id IS NULL);

CREATE OR REPLACE FUNCTION agent_commands_fail_open_restores() RETURNS trigger AS $$
BEGIN
  -- Every unfinished restore naming the backup must be closed here: the CHECK refuses a
  -- pending or claimed restore with no backup, which SET NULL would otherwise produce. One
  -- still OPEN says why it ended (`backup_deleted`); one that had already LAPSED keeps the
  -- reason it already read as -- `expired` / `timeout`, the same windows as
  -- services/commands.js (PENDING via expires_at, CLAIMED_TTL_MS = 30 minutes, pinned in
  -- test/runtime.test.js) -- so deleting a backup never rewrites history (CISO, Architect).
  UPDATE agent_commands
     SET state = 'failed',
         error_code = CASE
           WHEN state = 'pending' AND expires_at <= now() THEN 'expired'
           WHEN state = 'claimed' AND claimed_at <= now() - interval '30 minutes' THEN 'timeout'
           ELSE 'backup_deleted' END,
         finished_at = CASE
           WHEN state = 'pending' AND expires_at <= now() THEN expires_at
           WHEN state = 'claimed' AND claimed_at <= now() - interval '30 minutes' THEN claimed_at + interval '30 minutes'
           ELSE now() END
   WHERE backup_id = OLD.id AND state IN ('pending', 'claimed')
     -- Not while the OWNER is being deleted: the cascade removes these rows anyway, and an
     -- UPDATE of a row the same transaction wrote would re-check its user FK and fail.
     AND EXISTS (SELECT 1 FROM users u WHERE u.id = agent_commands.user_id);
  RETURN OLD;
END $$ LANGUAGE plpgsql;

DROP TRIGGER IF EXISTS save_backups_fail_open_restores ON save_backups;
CREATE TRIGGER save_backups_fail_open_restores
  BEFORE DELETE ON save_backups
  FOR EACH ROW EXECUTE FUNCTION agent_commands_fail_open_restores();
