-- LocalClub 2 stores a credential per assignment. Keep every account_id and
-- D2 admission in place, including disabled staff and offline link groups.
DO $legacy$
BEGIN
    IF to_regclass('club.staff_identity') IS NOT NULL OR to_regrole('club_role_list') IS NOT NULL
       OR to_regnamespace('migo_channel') IS NOT NULL OR to_regnamespace('migo_catalog') IS NOT NULL
       OR to_regnamespace('migo_c2_gate') IS NOT NULL
       OR NOT EXISTS (SELECT FROM club.staff_account)
       OR NOT EXISTS (SELECT FROM pg_class WHERE oid='club.staff_account'::regclass
                      AND relrowsecurity AND relforcerowsecurity)
       OR EXISTS (
           SELECT FROM club.staff_account a LEFT JOIN club.d2_account d USING(account_id)
           WHERE d.account_id IS NULL OR (a.tenant,a.venue,a.actor,a.staff_id)
               IS DISTINCT FROM (d.tenant,d.venue,d.actor,d.staff_id))
       OR NOT has_function_privilege('club_restart','club.enroll(jsonb)','EXECUTE')
    THEN RAISE EXCEPTION 'Expected original LocalClub 2 accounts'; END IF;
END $legacy$;

-- include identity.sql
-- The volatile default runs once per row. Never group by a display name,
-- staff number or role. New enrollment must supply an explicit identity.
ALTER TABLE club.staff_account ADD COLUMN identity_id uuid NOT NULL DEFAULT gen_random_uuid();
ALTER TABLE club.staff_account ALTER COLUMN identity_id DROP DEFAULT;
INSERT INTO club.staff_identity(tenant,venue,identity_id,digest)
    SELECT tenant,venue,identity_id,digest FROM club.staff_account;
DO $mapping$
BEGIN
    IF EXISTS (
        SELECT FROM club.staff_account a FULL JOIN club.staff_identity i USING(tenant,venue,identity_id)
        WHERE a.digest IS NULL OR a.digest IS DISTINCT FROM i.digest)
       OR EXISTS (SELECT FROM club.staff_account GROUP BY identity_id HAVING count(*)<>1)
    THEN RAISE EXCEPTION 'Incomplete staff identity mapping'; END IF;
END $mapping$;
DROP POLICY verified_account ON club.staff_account;
ALTER TABLE club.staff_account
    ADD UNIQUE(tenant,venue,identity_id,actor),
    ADD FOREIGN KEY(tenant,venue,identity_id) REFERENCES club.staff_identity,
    DROP COLUMN digest;

-- include staff-roles.sql
DO $privileges$
BEGIN
    IF EXISTS (
        SELECT FROM pg_class WHERE oid IN ('club.staff_identity'::regclass,'club.staff_account'::regclass)
        AND NOT (relrowsecurity AND relforcerowsecurity))
       OR EXISTS (
        SELECT FROM pg_roles WHERE rolname IN
            ('club_login','club_runtime','club_play','club_dispatch','club_restart','club_role_list','club_enroll')
        AND (rolsuper OR rolbypassrls OR (rolname IN ('club_role_list','club_enroll') AND rolcanlogin)
            OR has_column_privilege(oid,'club.staff_identity','digest','SELECT')<>(rolname='club_login')
            OR has_any_column_privilege(oid,'club.staff_identity','INSERT')<>(rolname='club_enroll')
            OR has_any_column_privilege(oid,'club.staff_identity','UPDATE')
            OR has_table_privilege(oid,'club.staff_identity','DELETE,TRUNCATE')
            OR has_function_privilege(oid,'club.enroll(jsonb)','EXECUTE')<>(rolname IN ('club_restart','club_enroll'))
            OR has_function_privilege(oid,'club.login_roles()','EXECUTE')<>(rolname IN ('club_login','club_role_list'))
            OR has_function_privilege(oid,'club.staff_roles()','EXECUTE')<>(rolname IN ('club_login','club_role_list'))))
    THEN RAISE EXCEPTION 'Invalid staff role permissions'; END IF;
END $privileges$;
