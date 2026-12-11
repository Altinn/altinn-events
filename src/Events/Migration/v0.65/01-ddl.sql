-- This change is catalog-only, but needs a brief ACCESS EXCLUSIVE lock. Fail fast rather than
-- queue behind long-running queries and block inserts.
SET lock_timeout = '5s';
ALTER TABLE events.events ALTER COLUMN registeredtime SET DEFAULT now();
