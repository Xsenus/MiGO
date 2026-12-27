-- Одноразовый D2. Ресурс может работать на нескольких площадках, доступ выдаётся отдельно на каждую.
CREATE TABLE migo_d2_scope.coach_admission (
    tenant_id uuid NOT NULL,
    account_id uuid NOT NULL,
    admission_id uuid NOT NULL,
    venue_id uuid NOT NULL,
    coach_id uuid NOT NULL CHECK (coach_id <> '00000000-0000-0000-0000-000000000000'),
    -- BEFORE UPDATE сверяет всю строку при отзыве. В этот момент вычисляемое поле NEW ещё не готово.
    kind text NOT NULL DEFAULT 'coach' CHECK (kind='coach'),
    grant_id bigint GENERATED ALWAYS AS IDENTITY CHECK (grant_id > 0),
    revoked_at timestamptz CHECK (isfinite(revoked_at)),
    PRIMARY KEY (tenant_id,grant_id),
    FOREIGN KEY (tenant_id,account_id,admission_id)
        REFERENCES migo_session_store.membership_admission(tenant_id,account_id,admission_id),
    FOREIGN KEY (tenant_id,venue_id,coach_id) REFERENCES migo_catalog.resource_venue(tenant_id,venue_id,resource_id),
    FOREIGN KEY (tenant_id,coach_id,kind) REFERENCES migo_catalog.resource(tenant_id,id,kind)
);
CREATE UNIQUE INDEX one_coach_per_admission ON migo_d2_scope.coach_admission(tenant_id,account_id,admission_id,venue_id)
    WHERE revoked_at IS NULL;
CREATE UNIQUE INDEX one_account_per_coach ON migo_d2_scope.coach_admission(tenant_id,venue_id,coach_id)
    WHERE revoked_at IS NULL;
CREATE TRIGGER revoke_coach BEFORE UPDATE ON migo_d2_scope.coach_admission
    FOR EACH ROW EXECUTE FUNCTION migo_session_store.one_way_revocation();

-- Отдельная проекция сохраняет исходный набор колонок у прежних читателей C1/C2.
-- Отсутствие строки означает бронь без тренера. Назначение не зависит от наличия логина.
CREATE TABLE migo_d2_scope.booking_coach (
    tenant_id uuid NOT NULL,
    venue_id uuid NOT NULL,
    id uuid NOT NULL,
    coach_id uuid NOT NULL,
    kind text GENERATED ALWAYS AS ('coach'::text) STORED,
    PRIMARY KEY (tenant_id,venue_id,id),
    FOREIGN KEY (tenant_id,venue_id,id) REFERENCES migo_c1_read.booking(tenant_id,venue_id,id) ON DELETE CASCADE,
    FOREIGN KEY (tenant_id,venue_id,coach_id) REFERENCES migo_catalog.resource_venue(tenant_id,venue_id,resource_id),
    FOREIGN KEY (tenant_id,coach_id,kind) REFERENCES migo_catalog.resource(tenant_id,id,kind)
);
CREATE INDEX d2_coach_schedule ON migo_d2_scope.booking_coach(tenant_id,venue_id,coach_id,id);
-- При переназначении меняется версия календаря даже без UPDATE в самой брони.
CREATE TRIGGER coach_revision AFTER INSERT OR UPDATE OR DELETE ON migo_d2_scope.booking_coach
    FOR EACH ROW EXECUTE FUNCTION migo_c1_read.advance_data_revision();

ALTER TABLE migo_d2_scope.coach_admission ENABLE ROW LEVEL SECURITY;
ALTER TABLE migo_d2_scope.coach_admission FORCE ROW LEVEL SECURITY;
ALTER TABLE migo_d2_scope.booking_coach ENABLE ROW LEVEL SECURITY;
ALTER TABLE migo_d2_scope.booking_coach FORCE ROW LEVEL SECURITY;
CREATE POLICY owner_tenant ON migo_d2_scope.coach_admission TO migo_owner
    USING (tenant_id=migo_catalog.tenant_scope()) WITH CHECK (tenant_id=migo_catalog.tenant_scope());
CREATE POLICY owner_tenant ON migo_d2_scope.booking_coach TO migo_owner
    USING (tenant_id=migo_catalog.tenant_scope()) WITH CHECK (tenant_id=migo_catalog.tenant_scope());

GRANT USAGE ON SCHEMA migo_d2_scope,migo_session_store,migo_catalog,migo_c1_read TO migo_d2_coach_reader;
GRANT EXECUTE ON FUNCTION migo_catalog.tenant_scope(),migo_session_store.scope_uuid(text) TO migo_d2_coach_reader;
GRANT SELECT (tenant_id,account_id,admission_id,admitted_at,revoked_at)
    ON migo_session_store.membership_admission TO migo_d2_coach_reader;
GRANT SELECT (tenant_id,account_id,admission_id,session_id,starts_at,expires_at,revoked_at)
    ON migo_session_store.verified_session TO migo_d2_coach_reader;
GRANT SELECT (tenant_id,enabled,revision) ON migo_c1_read.tenant_state TO migo_d2_coach_reader;
GRANT SELECT (tenant_id,account_id,admission_id,venue_id,coach_id,grant_id,revoked_at)
    ON migo_d2_scope.coach_admission TO migo_d2_coach_reader;
GRANT SELECT (tenant_id,venue_id,id,coach_id) ON migo_d2_scope.booking_coach TO migo_d2_coach_reader;
GRANT SELECT (tenant_id,venue_id,data_revision) ON migo_c1_read.venue_calendar_projection TO migo_d2_coach_reader;
GRANT SELECT (tenant_id,venue_id,id,starts_at,ends_at,state) ON migo_c1_read.booking TO migo_d2_coach_reader;

CREATE POLICY d2_coach ON migo_session_store.verified_session FOR SELECT TO migo_d2_coach_reader
    USING (tenant_id=migo_catalog.tenant_scope() AND account_id=migo_session_store.scope_uuid('migo.session_subject_id')
           AND session_id=migo_session_store.scope_uuid('migo.d2_session_id'));
CREATE POLICY d2_coach ON migo_session_store.membership_admission FOR SELECT TO migo_d2_coach_reader
    USING (tenant_id=migo_catalog.tenant_scope() AND account_id=migo_session_store.scope_uuid('migo.session_subject_id'));
CREATE POLICY d2_coach ON migo_c1_read.tenant_state FOR SELECT TO migo_d2_coach_reader
    USING (tenant_id=migo_catalog.tenant_scope());
CREATE POLICY d2_coach ON migo_d2_scope.coach_admission FOR SELECT TO migo_d2_coach_reader
    USING (tenant_id=migo_catalog.tenant_scope() AND account_id=migo_session_store.scope_uuid('migo.session_subject_id')
           AND revoked_at IS NULL AND (tenant_id,account_id,admission_id) IN (
               SELECT s.tenant_id,s.account_id,s.admission_id
               FROM migo_session_store.verified_session s
               JOIN migo_session_store.membership_admission m USING (tenant_id,account_id,admission_id)
               JOIN migo_c1_read.tenant_state t USING (tenant_id)
               WHERE t.enabled AND m.revoked_at IS NULL AND s.revoked_at IS NULL AND m.admitted_at<=s.starts_at
                 AND s.starts_at<=statement_timestamp() AND statement_timestamp()<s.expires_at));
CREATE POLICY d2_coach ON migo_c1_read.venue_calendar_projection FOR SELECT TO migo_d2_coach_reader
    USING (tenant_id=migo_catalog.tenant_scope() AND (tenant_id,venue_id) IN (
        SELECT tenant_id,venue_id FROM migo_d2_scope.coach_admission));
CREATE POLICY d2_coach ON migo_d2_scope.booking_coach FOR SELECT TO migo_d2_coach_reader
    USING (tenant_id=migo_catalog.tenant_scope() AND (tenant_id,venue_id,coach_id) IN (
        SELECT tenant_id,venue_id,coach_id FROM migo_d2_scope.coach_admission));
CREATE POLICY d2_coach ON migo_c1_read.booking FOR SELECT TO migo_d2_coach_reader
    -- Скалярный подзапрос по PK не собирает хеш всех назначений. Без видимой по RLS строки
    -- результат NULL, доступ закрыт. RLS booking_coach проверяет тренера и действующий допуск.
    USING (tenant_id=migo_catalog.tenant_scope() AND (
        SELECT true FROM migo_d2_scope.booking_coach AS c
        WHERE (c.tenant_id,c.venue_id,c.id)=(booking.tenant_id,booking.venue_id,booking.id)));

-- Один и тот же локальный ID тренера в двух клубах. В A2 есть занятие, но чтение не назначено.
DO $$
DECLARE
    subject constant uuid := '30000000-0000-0000-0000-000000000010';
    admission constant uuid := '70000000-0000-0000-0000-000000000010';
    coach constant uuid := '30000000-0000-0000-0000-000000000003';
    fixture record;
BEGIN
    FOR fixture IN SELECT * FROM (VALUES
        ('10000000-0000-0000-0000-000000000001'::uuid,'50000000-0000-0000-0000-000000000020'::uuid),
        ('10000000-0000-0000-0000-000000000002'::uuid,'50000000-0000-0000-0000-000000000030'::uuid)
    ) AS pairs(tenant,session_id) LOOP
        PERFORM set_config('migo.tenant_id',fixture.tenant::text,true);
        INSERT INTO migo_session_store.membership_admission(tenant_id,account_id,admission_id,admitted_at)
            VALUES (fixture.tenant,subject,admission,statement_timestamp()-interval '2 hours');
        INSERT INTO migo_session_store.verified_session(tenant_id,account_id,admission_id,session_id,starts_at,expires_at)
            VALUES (fixture.tenant,subject,admission,fixture.session_id,
                    statement_timestamp()-interval '1 hour',statement_timestamp()+interval '1 hour');
        INSERT INTO migo_d2_scope.coach_admission(tenant_id,account_id,admission_id,venue_id,coach_id)
            VALUES (fixture.tenant,subject,admission,'20000000-0000-0000-0000-000000000001',coach);
        INSERT INTO migo_d2_scope.booking_coach(tenant_id,venue_id,id,coach_id)
            SELECT tenant_id,venue_id,id,coach FROM migo_c1_read.booking
            WHERE tenant_id=fixture.tenant AND id='40000000-0000-0000-0000-000000000001';
    END LOOP;
END;
$$;
