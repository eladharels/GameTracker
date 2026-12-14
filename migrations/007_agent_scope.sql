-- Widen api_tokens.scopes to allow the `agent` scope (ROADMAP AG-2b, agent/PLAN.md R1).
--
-- WIDEN-ONLY, and in its own migration, because a rollback cannot undo a schema: the
-- previous release must run on this one. It does -- since AG-2a (deployed first) a
-- release that does not know `agent` parses such a row to NO scopes and refuses the
-- token, where before it would have read it as `library`.
--
-- Exactly '["agent"]' and no combination: an agent token is never also a library or
-- admin token (services/auth.js#normaliseScopes refuses the mix). The CHECK states the
-- same rule in the data, as 003 did for the first three values.
--
-- The constraint was declared inline in 003, so Postgres named it
-- api_tokens_scopes_check. Dropped and re-added in this one transaction. NOT `IF EXISTS`:
-- were the name ever different, that would drop nothing, keep the old three-value CHECK
-- beside the new one, and every pairing would fail at run time. Better that the migration
-- fails, which stops the deploy.
ALTER TABLE api_tokens DROP CONSTRAINT api_tokens_scopes_check;
ALTER TABLE api_tokens ADD CONSTRAINT api_tokens_scopes_check
  CHECK (scopes IN ('["library"]', '["admin"]', '["admin","library"]', '["agent"]'));
