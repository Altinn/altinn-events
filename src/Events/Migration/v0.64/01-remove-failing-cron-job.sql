-- Remove the nightly cleanup job scheduled in v0.19. It targets events.events_app, which was dropped in v0.29.
DO
$do$
BEGIN
	IF EXISTS (SELECT 1 FROM pg_namespace WHERE nspname = 'cron') THEN
		PERFORM cron.unschedule(jobid)
		FROM cron.job
		WHERE command LIKE '%events.events_app%';
	END IF;
END
$do$;
