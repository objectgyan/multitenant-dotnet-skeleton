-- Local development only (docker compose). Runs once, as the database owner, when the volume is
-- first created. The app connects as skeleton_app, which can't bypass row-level security; the
-- owner (skeleton) runs migrations, then grants skeleton_app its table access
-- (RowLevelSecurity.GrantAppRole, at Development startup). Passwords here are local-only
-- placeholders, not secrets.
CREATE ROLE skeleton_app LOGIN PASSWORD 'skeleton-app-local-only' NOSUPERUSER NOBYPASSRLS;
GRANT CONNECT ON DATABASE skeleton TO skeleton_app;

-- The worker's own role: like skeleton_app, no superuser and no BYPASSRLS. A background job gets
-- no wider rights than a request (README checkpoint 12).
CREATE ROLE skeleton_worker LOGIN PASSWORD 'skeleton-worker-local-only' NOSUPERUSER NOBYPASSRLS;
GRANT CONNECT ON DATABASE skeleton TO skeleton_worker;
