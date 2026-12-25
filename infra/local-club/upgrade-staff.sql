-- Trusted stopped copies only. Never replay a module's DDL or its default
-- policies over an installed module. Reject inconsistent markers instead.
DO $staff_update$
DECLARE
    devices int := num_nonnulls(to_regrole('club_device_guard'),
        to_regprocedure('club.personal_devices(uuid,uuid)'), to_regprocedure('club.end_other_device(uuid)'))
        + (SELECT count(*) FROM pg_attribute WHERE attrelid='club.tariff_session'::regclass
           AND NOT attisdropped AND attname IN ('device_ref','opened_via','closed_by_device'));
    reissue int := num_nonnulls(to_regrole('club_reissue_guard'), to_regclass('club.staff_code_change'),
        to_regprocedure('club.reissue_roles(text,integer)'),
        to_regprocedure('club.reissue_code(uuid,uuid,uuid[],bytea)'))
        + (SELECT count(*) FROM pg_attribute WHERE attrelid='club.staff_identity'::regclass
           AND NOT attisdropped AND attname='code_revision');
    settings int := num_nonnulls(to_regclass('club.channel_login'), to_regprocedure('club.valid_login_rules(text[])'));
    recovery int := num_nonnulls(to_regclass('club.recovery_policy'), to_regclass('club.recovery_group'),
        to_regrole('club_recovery_guard'), to_regprocedure('club.recovery_roles()'),
        to_regprocedure('club.recover_code(text,uuid,integer,uuid,timestamptz,bytea)'))
        + (SELECT count(*) FROM pg_attribute WHERE attrelid=to_regclass('club.staff_code_change')
           AND NOT attisdropped AND attname='recovery_provider');
BEGIN
    IF devices NOT IN (0,6) OR reissue NOT IN (0,5) OR settings NOT IN (0,2) OR recovery NOT IN (0,6)
       OR (recovery>0 AND reissue=0)
       OR (@from@=3 AND (settings+recovery<>0 OR to_regnamespace('migo_channel') IS NOT NULL))
       OR (@from@=5 AND (to_regclass('migo_channel.binding') IS NULL OR to_regclass('club.channel_policy') IS NULL))
    THEN RAISE EXCEPTION 'Unexpected staff modules'; END IF;
    IF devices>0 AND reissue>0 AND (@from@=3 OR (settings>0 AND recovery>0))
    THEN RAISE EXCEPTION 'Staff modules already installed'; END IF;

    IF devices=0 THEN
        -- include staff-devices.sql
    END IF;
    IF reissue=0 THEN
        -- include staff-reissue.sql
    END IF;
    IF @from@=5 AND settings=0 THEN
        -- include channel-login.sql
    END IF;
    IF @from@=5 AND recovery=0 THEN
        -- include channel-recovery.sql
    END IF;
END $staff_update$;
