-- Work the web app queues for a paired computer (ROADMAP AG-2b part 3, agent/PLAN.md R4).
--
-- A command names a backup or a game key and NOTHING else: never a path, never a program.
-- The most the server can ask of a computer is "restore this backup of yours", "back this
-- game up now" or "scan again" -- so a compromised server account cannot turn the agent
-- into a remote shell.
--
-- Lifecycle: pending -> claimed (delivered in a heartbeat, exactly once, only to its own
-- computer) -> succeeded | failed. A pending command nobody claimed within 5 minutes is
-- never delivered (expires_at); a claimed one with no result within 30 minutes reads as
-- failed/timeout (services/commands.js). Additive only: the previous release never reads it.
CREATE TABLE IF NOT EXISTS agent_commands (
  id           BIGSERIAL PRIMARY KEY,
  user_id      INTEGER NOT NULL REFERENCES users(id) ON DELETE CASCADE ON UPDATE CASCADE,
  agent_id     INTEGER NOT NULL REFERENCES agents(id) ON DELETE CASCADE,
  kind         TEXT NOT NULL CHECK (kind IN ('restore', 'backup', 'rescan')),
  -- A restore names the backup; deleting that backup cancels the command with it.
  backup_id    INTEGER REFERENCES save_backups(id) ON DELETE CASCADE,
  game_key     TEXT CHECK (game_key IS NULL OR length(game_key) BETWEEN 1 AND 200),
  state        TEXT NOT NULL DEFAULT 'pending'
               CHECK (state IN ('pending', 'claimed', 'succeeded', 'failed')),
  created_at   TIMESTAMPTZ NOT NULL DEFAULT now(),
  expires_at   TIMESTAMPTZ NOT NULL,
  claimed_at   TIMESTAMPTZ,
  finished_at  TIMESTAMPTZ,
  -- A CLOSED reason the agent reports; never free text from the computer.
  error_code   TEXT CHECK (error_code IS NULL OR error_code ~ '^[a-z_]{1,40}$'),
  CHECK ((kind = 'restore') = (backup_id IS NOT NULL)),
  CHECK (kind <> 'backup' OR game_key IS NOT NULL)
);
CREATE INDEX IF NOT EXISTS idx_agent_commands_agent_state ON agent_commands(agent_id, state);
CREATE INDEX IF NOT EXISTS idx_agent_commands_user ON agent_commands(user_id, created_at DESC);
