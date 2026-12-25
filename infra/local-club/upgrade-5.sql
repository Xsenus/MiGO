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

-- include source.sql
-- include link-reader.sql
-- include channel-removal.sql
-- Only format 4 can carry a historical proof without its confirmation time.
DO $history$
BEGIN
    IF @from@=4 THEN ALTER TABLE club.channel_removal ALTER COLUMN linked_at DROP NOT NULL; END IF;
END $history$;

DO $after$
BEGIN
    IF EXISTS (
        SELECT FROM migo_channel.binding b
        FULL JOIN prior_bindings old USING(tenant_id,account_id,intent_id,provider,installation_id,subject_id)
        LEFT JOIN migo_channel.consumed c USING(tenant_id,account_id,intent_id,provider,installation_id,subject_id)
        WHERE old.intent_id IS NULL OR c.event_id IS NULL OR b.linked_at IS NOT NULL OR b.link_version IS NULL)
        OR EXISTS (SELECT FROM migo_channel.binding GROUP BY link_version HAVING count(*)>1)
        OR EXISTS (
            SELECT FROM migo_c1_read.tenant_state t LEFT JOIN club.channel_policy p USING(tenant_id)
            WHERE p.revision IS DISTINCT FROM 1 OR p.allowed IS NOT TRUE)
        OR EXISTS (
            SELECT FROM pg_class WHERE oid IN ('club.channel_policy'::regclass,'club.channel_removal'::regclass,
                                                'migo_channel.binding'::regclass)
            AND NOT (relrowsecurity AND relforcerowsecurity))
        OR EXISTS (
            SELECT FROM pg_roles WHERE rolname IN
                ('club_login','club_runtime','club_play','channel_consent','channel_writer','club_restart')
            AND (rolsuper OR rolbypassrls OR pg_has_role(oid,'club_channel_guard','MEMBER')
                 OR has_table_privilege(oid,'migo_channel.binding','DELETE,TRUNCATE')
                 OR has_any_column_privilege(oid,'club.channel_removal','INSERT,UPDATE,SELECT')
                 OR has_any_column_privilege(oid,'club.channel_policy','INSERT')<>(rolname='club_runtime')
                 OR has_function_privilege(oid,'club.remove_channel(text,uuid,int)','EXECUTE')<>(rolname='club_login')
                 OR has_function_privilege(oid,'club.link_status()','EXECUTE')<>(rolname IN ('club_login','club_runtime'))))
    THEN RAISE EXCEPTION 'Invalid channel upgrade'; END IF;
    UPDATE club.installation SET format=5 WHERE singleton AND format=@from@ AND id='@installation@';
    IF NOT FOUND THEN RAISE EXCEPTION 'Changed LocalClub source'; END IF;
END $after$;
COMMIT;
SELECT 'ok' AS migo_upgrade_complete FROM club.installation WHERE format=5 AND id='@installation@';
