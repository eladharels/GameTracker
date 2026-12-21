-- A sixth library status: `paused` -- a game the owner started and put on hold to play
-- something else. services/stats.js does not count the time a game spends paused, so its
-- play time freezes until it is set back to `playing`.
--
-- WIDENS the three status CHECKs (user_games.status, and the event log's from_status and
-- to_status) by exactly one value. Nothing is narrowed and no row is rewritten, so the
-- PREVIOUS release runs on this schema (CLAUDE.md: every migration must leave it able to).
-- After a rollback a `paused` row is still served as it is stored: the previous SPA
-- shows it under no tab and the previous Android app labels it "Unknown", but nothing
-- rejects or rewrites it, and setting a new status from there works as before.
--
-- The event-log CHECKs were declared inline in 005, so Postgres named them. They are
-- found in the catalog by table and column rather than by a guessed name: DROP ...
-- IF EXISTS on a name that turned out wrong would pass silently and leave the narrower
-- CHECK in force, and the first pause would then fail at write time, not here.

ALTER TABLE user_games DROP CONSTRAINT IF EXISTS user_games_status_chk;
ALTER TABLE user_games
  ADD CONSTRAINT user_games_status_chk
  CHECK (status IS NULL OR status IN ('wishlist', 'playing', 'paused', 'done', 'backlog', 'unreleased'));

DO $$
DECLARE
  c record;
  dropped integer := 0;
BEGIN
  FOR c IN
    SELECT con.conname
      FROM pg_constraint con
      JOIN pg_attribute att
        ON att.attrelid = con.conrelid AND att.attnum = ANY (con.conkey)
     WHERE con.conrelid = 'user_game_status_events'::regclass
       AND con.contype = 'c'
       AND att.attname IN ('from_status', 'to_status')
  LOOP
    EXECUTE format('ALTER TABLE user_game_status_events DROP CONSTRAINT %I', c.conname);
    dropped := dropped + 1;
  END LOOP;
  -- 005 declared exactly two. Anything else means the schema is not the one this file
  -- was written against: stop (schema-migrate.js rolls the file back and refuses to start).
  IF dropped <> 2 THEN
    RAISE EXCEPTION 'expected 2 status CHECKs on user_game_status_events, found %', dropped;
  END IF;
END $$;

-- The IS NULL disjunct on from_status is MANDATORY: NULL means "the game was added"
-- (005's header).
ALTER TABLE user_game_status_events
  ADD CONSTRAINT user_game_status_events_from_status_check
  CHECK (from_status IS NULL
         OR from_status IN ('wishlist', 'playing', 'paused', 'done', 'backlog', 'unreleased'));
ALTER TABLE user_game_status_events
  ADD CONSTRAINT user_game_status_events_to_status_check
  CHECK (to_status IN ('wishlist', 'playing', 'paused', 'done', 'backlog', 'unreleased'));
