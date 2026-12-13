CREATE OR REPLACE FUNCTION events.get_config()
RETURNS TABLE (key text, value text)
LANGUAGE sql STABLE
AS $$
	SELECT config.key, config.value FROM events.config;
$$;

GRANT EXECUTE ON FUNCTION events.get_config() TO platform_events;
