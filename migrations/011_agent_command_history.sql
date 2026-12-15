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
  UPDATE agent_commands
     SET state = 'failed', error_code = 'backup_deleted', finished_at = now()
   WHERE backup_id = OLD.id AND state IN ('pending', 'claimed');
  RETURN OLD;
END $$ LANGUAGE plpgsql;

DROP TRIGGER IF EXISTS save_backups_fail_open_restores ON save_backups;
CREATE TRIGGER save_backups_fail_open_restores
  BEFORE DELETE ON save_backups
  FOR EACH ROW EXECUTE FUNCTION agent_commands_fail_open_restores();
