CREATE TABLE IF NOT EXISTS events.podstate (
	id uuid PRIMARY KEY,
	created timestamptz NOT NULL,
	lastrefreshed timestamptz NOT NULL
);

CREATE TABLE IF NOT EXISTS events.config (
	key text PRIMARY KEY,
	value text NOT NULL
);

CREATE UNIQUE INDEX IF NOT EXISTS config_key_case_insensitive ON events.config (lower(key));

GRANT SELECT, INSERT, UPDATE, DELETE ON events.podstate TO platform_events;
GRANT SELECT ON events.config TO platform_events;

COMMENT ON TABLE events.config IS
	'Optional dynamic configuration overrides. Deleting a key restores the static setting.';
