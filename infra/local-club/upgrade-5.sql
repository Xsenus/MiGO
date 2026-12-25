-- include source.sql
-- include link-reader.sql
-- include channel-removal.sql
-- include channel-login.sql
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
            SELECT FROM pg_class WHERE oid IN ('club.channel_policy'::regclass,'club.channel_removal'::regclass,'club.channel_login'::regclass,
                                                'migo_channel.binding'::regclass)
            AND NOT (relrowsecurity AND relforcerowsecurity))
        OR EXISTS (
            SELECT FROM pg_roles WHERE rolname IN
                ('club_login','club_runtime','club_play','channel_consent','channel_writer','club_restart')
            AND (rolsuper OR rolbypassrls OR pg_has_role(oid,'club_channel_guard','MEMBER')
                 OR has_table_privilege(oid,'migo_channel.binding','DELETE,TRUNCATE')
                 OR has_any_column_privilege(oid,'club.channel_removal','INSERT,UPDATE,SELECT')
                 OR has_any_column_privilege(oid,'club.channel_policy','INSERT')<>(rolname='club_runtime')
                 OR has_any_column_privilege(oid,'club.channel_login','INSERT')<>(rolname='club_runtime')
                 OR has_function_privilege(oid,'club.remove_channel(text,uuid,int)','EXECUTE')<>(rolname='club_login')
                 OR has_function_privilege(oid,'club.link_status()','EXECUTE')<>(rolname IN ('club_login','club_runtime'))))
    THEN RAISE EXCEPTION 'Invalid channel upgrade'; END IF;
END $after$;
