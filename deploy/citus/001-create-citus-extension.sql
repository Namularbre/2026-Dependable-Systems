-- Runs at initdb, before the other init scripts (same as citusdata/citus).
BEGIN;
CREATE EXTENSION citus;
UPDATE pg_dist_node_metadata SET metadata = jsonb_insert(metadata, '{docker}', 'true');
COMMIT;
