DO $$
BEGIN
    IF EXISTS (
        SELECT 1
        FROM pg_namespace
        WHERE nspname = 'cron'
    ) THEN
        PERFORM cron.schedule_in_database(
            'rebuild-index-idx_events_sequenceno_filtered',
            '0 2 * * *',
            'reindex index concurrently events.idx_events_sequenceno_filtered',
            'eventsdb'
        );
    END IF;
END
$$;