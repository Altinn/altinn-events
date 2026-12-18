-- This change is catalog-only, but needs a brief ACCESS EXCLUSIVE lock. Fail fast rather than
-- queue behind long-running queries and block inserts.
SET lock_timeout = '5s';
ALTER TABLE events.events ALTER COLUMN registeredtime SET DEFAULT now();

-- The cloud event's own time, as an absolute instant. Nullable and without a default,
-- so adding it is catalog-only (no table rewrite). Existing rows remain NULL.
ALTER TABLE events.events ADD COLUMN IF NOT EXISTS eventtime timestamptz;
