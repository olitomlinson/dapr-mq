-- The ledger of a throughput run: what was published and what was handled, one row per event, and the
-- views that reconcile it. Applied by the run Job (Ledger.cs); safe to apply again.
--
-- It lives in its own Postgres, never DaprMQ's, and keeps every run. To look at one by hand:
--   SELECT * FROM missing WHERE run_id = 'tp-...';

CREATE TABLE IF NOT EXISTS events (
    -- Made by the writer, so a write repeated after a lost reply isn't a second event.
    id         uuid PRIMARY KEY,
    run_id     text NOT NULL,
    -- publishing: about to be enqueued. accepted: the enqueue returned.
    -- started, completed: a handler began, and finished, its work. Recorded before the ack.
    kind       text NOT NULL CHECK (kind IN ('publishing', 'accepted', 'started', 'completed')),
    message_id text NOT NULL,
    session    text,
    seq        bigint,
    pod        text NOT NULL,
    -- One per handler call, so its started and completed can be paired.
    delivery   uuid,
    -- This server's clock, so the pods' clocks don't matter.
    at         timestamptz NOT NULL DEFAULT clock_timestamp()
);

CREATE INDEX IF NOT EXISTS events_by_message ON events (run_id, message_id);
CREATE INDEX IF NOT EXISTS events_by_session ON events (run_id, session, at);

CREATE OR REPLACE VIEW messages AS
SELECT run_id, message_id, session, seq,
       min(at) FILTER (WHERE kind = 'accepted')    AS accepted_at,
       min(at) FILTER (WHERE kind = 'started')     AS first_started_at,
       min(at) FILTER (WHERE kind = 'completed')   AS first_completed_at,
       count(*) FILTER (WHERE kind = 'started')    AS starts,
       count(*) FILTER (WHERE kind = 'completed')  AS completions
FROM events
GROUP BY run_id, message_id, session, seq;

-- Accepted, and never handled to the end.
CREATE OR REPLACE VIEW missing AS
SELECT * FROM messages WHERE accepted_at IS NOT NULL AND completions = 0;

CREATE OR REPLACE VIEW duplicates AS
SELECT * FROM messages WHERE completions > 1;

-- A message that first started before every earlier message of its session had completed. Redeliveries
-- don't count: only a message's first start and first completion are compared.
CREATE OR REPLACE VIEW order_violations AS
SELECT *
FROM (
    SELECT m.*,
           max(first_completed_at) OVER earlier                        AS earlier_completed_at,
           count(*) FILTER (WHERE completions = 0) OVER earlier        AS earlier_not_completed
    FROM messages m
    WHERE session IS NOT NULL
    WINDOW earlier AS (PARTITION BY run_id, session ORDER BY seq ROWS BETWEEN UNBOUNDED PRECEDING AND 1 PRECEDING)
) m
WHERE first_started_at IS NOT NULL
  AND (earlier_not_completed > 0 OR first_started_at <= earlier_completed_at);

-- Two pods handling messages of one session at the same time.
CREATE OR REPLACE VIEW session_overlaps AS
WITH handled AS (
    SELECT s.run_id, s.session, s.message_id, s.pod, s.at AS started_at, c.at AS completed_at
    FROM events s
    JOIN events c ON c.run_id = s.run_id AND c.message_id = s.message_id AND c.delivery = s.delivery AND c.kind = 'completed'
    WHERE s.kind = 'started' AND s.session IS NOT NULL
)
SELECT a.run_id, a.session, a.message_id, a.pod, a.started_at, a.completed_at,
       b.message_id AS other_message_id, b.pod AS other_pod, b.started_at AS other_started_at
FROM handled a
JOIN handled b ON b.run_id = a.run_id AND b.session = a.session AND b.pod <> a.pod
              AND b.started_at > a.started_at AND b.started_at < a.completed_at;

-- Each wait for the next message to be handled for the first time while accepted ones remained. A wait
-- starts at the previous one, or when the first message arrived on an empty queue.
CREATE OR REPLACE VIEW stalls AS
WITH changes AS (
    SELECT run_id, message_id, accepted_at AS at, 1 AS change FROM messages WHERE accepted_at IS NOT NULL
    UNION ALL
    SELECT run_id, message_id, first_completed_at, -1 FROM messages WHERE first_completed_at IS NOT NULL
), backlog AS (
    SELECT *, sum(change) OVER (PARTITION BY run_id ORDER BY at, change DESC, message_id ROWS UNBOUNDED PRECEDING) AS remaining
    FROM changes
), progress AS (
    SELECT run_id, at, remaining, lead(at) OVER (PARTITION BY run_id ORDER BY at, change DESC, message_id) AS next_at
    FROM backlog
    WHERE change = -1 OR remaining = 1
)
SELECT run_id, at AS from_at, next_at AS to_at, remaining, extract(epoch FROM next_at - at)::double precision AS seconds
FROM progress
WHERE remaining > 0 AND next_at IS NOT NULL;

-- What chaos.py did to the run. recovered_at is when as many pods were ready as before; null if never.
CREATE TABLE IF NOT EXISTS faults (
    id           uuid PRIMARY KEY,
    run_id       text NOT NULL,
    name         text NOT NULL,
    targets      text NOT NULL,
    at           timestamptz NOT NULL DEFAULT clock_timestamp(),
    recovered_at timestamptz
);

-- Each fault with the longest stall that any of the time up to the next fault was part of.
CREATE OR REPLACE VIEW fault_effects AS
SELECT f.*, extract(epoch FROM recovered_at - at)::double precision AS ready_seconds,
       coalesce((SELECT max(s.seconds) FROM stalls s
                 WHERE s.run_id = f.run_id AND s.to_at > f.at AND s.from_at < f.until), 0) AS longest_stall_seconds
FROM (SELECT *, coalesce(lead(at) OVER (PARTITION BY run_id ORDER BY at), 'infinity') AS until FROM faults) f;
