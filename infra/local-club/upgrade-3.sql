-- LocalClub 3 has separate D2 assignments but no channel state. This path
-- requires an explicit opt-in and accepts neither a downgrade nor a partial run.
DO $accounts$
BEGIN
    IF to_regnamespace('migo_channel') IS NOT NULL OR to_regnamespace('migo_catalog') IS NOT NULL
       OR to_regnamespace('migo_c2_gate') IS NOT NULL
       OR NOT EXISTS (SELECT FROM club.staff_identity)
       OR NOT EXISTS (SELECT FROM club.staff_account)
       OR EXISTS (
           SELECT FROM club.staff_account a LEFT JOIN club.d2_account d USING(account_id)
           WHERE d.account_id IS NULL OR (a.tenant,a.venue,a.actor,a.staff_id)
               IS DISTINCT FROM (d.tenant,d.venue,d.actor,d.staff_id))
       OR NOT has_function_privilege('club_login','club.login_roles()','EXECUTE')
    THEN RAISE EXCEPTION 'Expected plain LocalClub 3 accounts'; END IF;
END $accounts$;

-- Both values are freshly generated inside the launcher, never read from a
-- request, file, environment variable or command line. The settings expire at COMMIT.
SET LOCAL club.consent_pass = '@consent@';
SET LOCAL club.writer_pass = '@writer@';
-- include consent.sql
-- include channel-links.sql
-- include link-status.sql
DO $empty$
BEGIN
    IF EXISTS (SELECT FROM migo_channel.intent)
       OR EXISTS (SELECT FROM migo_channel.binding)
       OR EXISTS (SELECT FROM migo_channel.consumed)
       OR EXISTS (SELECT FROM migo_channel.withdrawal)
       OR EXISTS (
           SELECT FROM migo_c1_read.tenant_state t
           CROSS JOIN (VALUES('Max'),('Telegram')) p(provider)
           LEFT JOIN migo_channel.installation i USING(tenant_id,provider)
           WHERE i.installation_id IS NULL)
    THEN RAISE EXCEPTION 'Expected two empty synthetic providers'; END IF;
END $empty$;
CREATE TEMP TABLE prior_bindings ON COMMIT DROP AS
    SELECT tenant_id,account_id,intent_id,provider,installation_id,subject_id FROM migo_channel.binding;
