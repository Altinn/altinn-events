drop index if exists events.idx_events_cloudevent_type;
drop index if exists events.idx_events_cloudevent_source;
drop index if exists events.idx_events_cloudevent_alternativesubject;

CREATE UNIQUE INDEX if not exists idx_events_id ON events.events USING btree (((cloudevent -> 'id'::text)));
drop index if exists events.idx_events_id_source;

ALTER INDEX IF EXISTS events.events_idempotencykey_idx RENAME TO idx_events_idempotencykey_idx;