-- Format 4 already has providers and assignments. Do not replay enrollment.
DO $existing$
BEGIN
    IF NOT EXISTS (
           SELECT FROM pg_proc WHERE oid='club.link_status()'::regprocedure
           AND proowner='club_tariff_guard'::regrole AND prosecdef
           AND proargnames=ARRAY['provider','installation','subject','simulated_user','confirmed',
                                  'pending','request_id','starts_at','expires_at'])
       OR NOT has_function_privilege('club_runtime','club.link_status()','EXECUTE')
       OR has_function_privilege('club_login','club.link_status()','EXECUTE')
       OR NOT has_column_privilege('channel_consent','migo_channel.intent','request_id','INSERT')
    THEN RAISE EXCEPTION 'Unsupported LocalClub source'; END IF;
END $existing$;

CREATE TEMP TABLE prior_bindings ON COMMIT DROP AS TABLE migo_channel.binding;

-- Format 4 recorded proof, but no confirmation time. Keep that time unknown.
-- Enforce non-null timestamps on new writes without backdating existing links.
ALTER TABLE migo_channel.binding ADD COLUMN link_version uuid NOT NULL DEFAULT gen_random_uuid(),
    ADD COLUMN linked_at timestamptz;
ALTER TABLE migo_channel.binding ALTER COLUMN linked_at SET DEFAULT clock_timestamp(),
    ADD CONSTRAINT new_confirmation_time CHECK (linked_at IS NOT NULL) NOT VALID;
DROP FUNCTION club.link_status();
