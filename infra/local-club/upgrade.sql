-- Offline only, on a private scratch copy. The launcher substitutes a parsed
-- installation UUID and a fixed set of resources for the selected source format.
BEGIN;
SET LOCAL search_path = pg_catalog,pg_temp;
SET LOCAL statement_timeout = '15s';
DO $before$
BEGIN
    IF current_setting('server_version_num')::int / 10000 <> 18
       OR NOT EXISTS (SELECT FROM club.installation WHERE singleton AND format=@from@ AND id='@installation@')
       OR NOT EXISTS (SELECT FROM migo_c1_read.tenant_state)
    THEN RAISE EXCEPTION 'Unsupported LocalClub source'; END IF;
END $before$;

-- include accounts.sql
-- include channels.sql

DO $finish$
BEGIN
    UPDATE club.installation SET format=@to@ WHERE singleton AND format=@from@ AND id='@installation@';
    IF NOT FOUND THEN RAISE EXCEPTION 'Changed LocalClub source'; END IF;
END $finish$;
COMMIT;
SELECT 'ok' AS migo_upgrade_complete FROM club.installation WHERE format=@to@ AND id='@installation@';
