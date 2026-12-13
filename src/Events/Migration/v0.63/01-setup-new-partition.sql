CREATE TABLE IF NOT EXISTS events.trace_log_y2027 PARTITION OF events.trace_log
FOR VALUES FROM ('2027-01-01') TO ('2028-01-01');

GRANT SELECT, INSERT, UPDATE, DELETE ON events.trace_log_y2027 TO platform_events;
