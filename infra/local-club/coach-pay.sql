-- Preserve the fallback of each new training sheet, including the initial
-- empty sheet. A new baseline must start a new tariff edition.
ALTER TABLE club.tariff_log
    ADD COLUMN base_day bigint NOT NULL DEFAULT 120000 CHECK(base_day>0),
    ADD COLUMN base_evening bigint NOT NULL DEFAULT 180000 CHECK(base_evening>0),
    ADD COLUMN evening_from int NOT NULL DEFAULT 17 CHECK(evening_from BETWEEN 9 AND 21),
    ADD COLUMN base_coach bigint NOT NULL DEFAULT 80000 CHECK(base_coach BETWEEN 0 AND 100000000);

-- Private LocalClub only. Each change records the acting owner and a complete
-- formula. A null formula removes the override from that date, never old rows.
CREATE TABLE club.coach_policy (
    tenant int NOT NULL, venue int NOT NULL, revision int NOT NULL CHECK (revision>0),
    actor text NOT NULL DEFAULT club.actor() CHECK (actor='owner'),
    staff_id int NOT NULL DEFAULT club.staff_id() CHECK (staff_id>0),
    author text NOT NULL DEFAULT current_setting('club.author'),
    request_id uuid NOT NULL, fingerprint bytea NOT NULL CHECK(octet_length(fingerprint)=32),
    recorded_at timestamptz NOT NULL DEFAULT clock_timestamp(),
    coach_role text NOT NULL DEFAULT 'coach' CHECK (coach_role='coach'),
    coach_id int CHECK(coach_id>0), effective date NOT NULL CHECK (isfinite(effective)),
    terms jsonb CHECK(jsonb_typeof(terms)='object'),
    PRIMARY KEY (tenant,venue,revision),
    UNIQUE (tenant,venue,staff_id,request_id),
    FOREIGN KEY(tenant,venue,actor,staff_id) REFERENCES club.staff_assignment(tenant,venue,actor,staff_id),
    FOREIGN KEY(tenant,venue,coach_role,coach_id) REFERENCES club.staff_assignment(tenant,venue,actor,staff_id)
);
ALTER TABLE club.coach_policy ENABLE ROW LEVEL SECURITY;
ALTER TABLE club.coach_policy FORCE ROW LEVEL SECURITY;
CREATE POLICY owner_rules ON club.coach_policy FOR SELECT TO club_runtime
    USING (club.allowed(tenant,venue) AND club.actor()='owner' AND club.staff_id()>0
        AND (SELECT club.staff_session_ok(false)));
CREATE POLICY owner_change ON club.coach_policy FOR INSERT TO club_runtime
    WITH CHECK (club.allowed(tenant,venue) AND actor=club.actor() AND staff_id=club.staff_id()
        AND author=current_setting('club.author') AND (SELECT club.staff_session_ok(true)));
GRANT SELECT, INSERT ON club.coach_policy TO club_runtime;
CREATE INDEX coach_effective ON club.coach_policy(tenant,venue,coach_id,effective DESC,revision DESC);

-- One immutable base per lesson. Corrections are replacement amounts, never
-- another lesson. Each version identifies both the original quote and evidence.
CREATE TABLE club.coach_accrual (
    tenant int NOT NULL, venue int NOT NULL, entry_id uuid NOT NULL,
    sequence int NOT NULL CHECK(sequence>0),
    previous int GENERATED ALWAYS AS (nullif(sequence-1,0)) STORED,
    actor text NOT NULL DEFAULT club.actor() CHECK(actor='owner'),
    staff_id int NOT NULL DEFAULT club.staff_id() CHECK(staff_id>0),
    author text NOT NULL DEFAULT current_setting('club.author'),
    request_id uuid NOT NULL, fingerprint bytea NOT NULL CHECK(octet_length(fingerprint)=32),
    recorded_at timestamptz NOT NULL DEFAULT clock_timestamp(),
    entry_version int NOT NULL, quote_version int NOT NULL CHECK(quote_version<=entry_version),
    rule_revision int NOT NULL, fee bigint NOT NULL CHECK(fee BETWEEN 0 AND 100000000),
    amount bigint NOT NULL CHECK(amount BETWEEN 0 AND 100000000),
    reason text NOT NULL CHECK(CASE WHEN sequence=1 THEN reason IN ('lesson','cancelled','no_show')
        ELSE reason IN ('rate_error','attendance_error','void') END),
    CHECK(reason<>'void' OR amount=0),
    PRIMARY KEY (tenant,venue,entry_id,sequence),
    UNIQUE (tenant,venue,staff_id,request_id),
    FOREIGN KEY(tenant,venue,actor,staff_id) REFERENCES club.staff_assignment(tenant,venue,actor,staff_id),
    FOREIGN KEY(tenant,venue,rule_revision) REFERENCES club.coach_policy(tenant,venue,revision),
    FOREIGN KEY(tenant,venue,entry_id,entry_version) REFERENCES club.receipt(tenant,venue,entry_id,version),
    FOREIGN KEY(tenant,venue,entry_id,quote_version) REFERENCES club.receipt(tenant,venue,entry_id,version),
    FOREIGN KEY(tenant,venue,entry_id,previous) REFERENCES club.coach_accrual(tenant,venue,entry_id,sequence)
);
ALTER TABLE club.coach_accrual ENABLE ROW LEVEL SECURITY;
ALTER TABLE club.coach_accrual FORCE ROW LEVEL SECURITY;
CREATE POLICY owner_ledger ON club.coach_accrual FOR SELECT TO club_runtime
    USING (club.allowed(tenant,venue) AND club.actor()='owner' AND club.staff_id()>0
        AND (SELECT club.staff_session_ok(false)));
CREATE POLICY owner_post ON club.coach_accrual FOR INSERT TO club_runtime
    WITH CHECK (club.allowed(tenant,venue) AND actor=club.actor() AND staff_id=club.staff_id()
        AND author=current_setting('club.author') AND (SELECT club.staff_session_ok(true)));
GRANT SELECT, INSERT ON club.coach_accrual TO club_runtime;

-- A dedicated read projection exposes no customer identities, credentials, raw receipts
-- or provider details. Only the authenticated owner can join it to historical tariff rules.
CREATE ROLE club_coach_basis NOLOGIN NOSUPERUSER NOBYPASSRLS;
GRANT USAGE ON SCHEMA club TO club_coach_basis;
GRANT EXECUTE ON FUNCTION club.scoped(int,int),club.allowed(int,int),club.actor(),club.staff_id(),
    club.staff_session_ok(boolean) TO club_coach_basis;
GRANT SELECT ON club.access TO club_coach_basis;
GRANT SELECT(tenant,venue,id,number,starts,court,coach,coach_id,price,status,payment,customer,version,provider)
    ON club.entry TO club_coach_basis;
GRANT SELECT(tenant,venue,entry_id,version,action,snapshot,tariff_revision,actor,request_id)
    ON club.receipt TO club_coach_basis;
GRANT SELECT ON club.payment_evidence TO club_coach_basis;
CREATE POLICY coach_lesson ON club.entry FOR SELECT TO club_coach_basis
    USING (club.allowed(tenant,venue) AND club.actor()='owner' AND club.staff_id()>0
        AND (SELECT club.staff_session_ok(false)));
CREATE POLICY coach_quote ON club.receipt FOR SELECT TO club_coach_basis
    USING (club.allowed(tenant,venue) AND club.actor()='owner' AND club.staff_id()>0
        AND (SELECT club.staff_session_ok(false)));

CREATE FUNCTION club.coach_lessons(t int,v int,day_start timestamptz)
RETURNS TABLE(id uuid,number bigint,starts timestamptz,court int,coach_id int,price bigint,
    status text,payment text,version int,quote_version int,tariff_revision int,consistent boolean,profile text)
LANGUAGE sql VOLATILE SECURITY DEFINER SET search_path = pg_catalog, club AS $$
    SELECT e.id,e.number,e.starts,e.court,e.coach_id,e.price,e.status,e.payment,e.version,
        q.version,q.tariff_revision,
        q.snapshot @> jsonb_build_object('id',e.id,'version',q.version,'price',e.price,
            'court',e.court,'coach',true,'coach_id',e.coach_id) AND
        (q.snapshot->>'starts')::timestamptz=e.starts AND last_event.snapshot @>
            jsonb_build_object('id',e.id,'version',e.version,'payment',e.payment,'status',e.status,
                'tenant',t,'venue',v,'number',e.number,'customer',e.customer,'price',e.price,'provider',e.provider) AND
        CASE e.status WHEN 'attended' THEN last_event.action='attend'
            WHEN 'cancelled' THEN last_event.action='cancel'
            ELSE last_event.action IN ('book','move','pay') END AND
        CASE WHEN e.payment='unpaid' THEN p.entry_id IS NULL OR p.no_charge
            ELSE p.verified AND p.customer=e.customer AND p.amount=e.price AND p.provider=e.provider
                AND (e.payment<>'paid' OR p.returned=0) AND p.revision<=e.version
                AND paid.action='pay' AND paid.actor=e.customer AND paid.request_id=p.request_id
                AND paid.snapshot @> jsonb_build_object('payment','paid','price',e.price,'provider',e.provider)
        END, e.customer
    FROM club.entry e
    LEFT JOIN LATERAL (
        SELECT r.version,r.tariff_revision,r.snapshot FROM club.receipt r
        WHERE (r.tenant,r.venue,r.entry_id)=(e.tenant,e.venue,e.id) AND r.action IN ('book','move')
            AND r.version<=e.version ORDER BY r.version DESC LIMIT 1
    ) q ON true
    -- Each key is unique. Keep the lookups correlated even when the planner
    -- has no statistics yet, instead of scanning the entire club for each lesson.
    LEFT JOIN LATERAL (
        SELECT r.snapshot,r.action FROM club.receipt r
        WHERE (r.tenant,r.venue,r.entry_id,r.version)=(e.tenant,e.venue,e.id,e.version)
        LIMIT 1
    ) last_event ON true
    LEFT JOIN LATERAL (
        SELECT evidence.* FROM club.payment_evidence evidence
        WHERE (evidence.tenant,evidence.venue,evidence.entry_id,evidence.item_id)=(t,v,e.id,e.id)
            AND evidence.kind='booking'
        LIMIT 1
    ) p ON true
    LEFT JOIN LATERAL (
        SELECT r.action,r.actor,r.request_id,r.snapshot FROM club.receipt r
        WHERE (r.tenant,r.venue,r.entry_id,r.version)=(e.tenant,e.venue,e.id,p.revision)
        LIMIT 1
    ) paid ON true
    WHERE e.tenant=t AND e.venue=v AND e.customer IN ('player','guest') AND e.coach AND e.coach_id>0
        AND e.starts>=day_start AND e.starts<day_start+interval '24 hours'
    ORDER BY e.starts,e.id LIMIT 501
$$;
ALTER FUNCTION club.coach_lessons(int,int,timestamptz) OWNER TO club_coach_basis;
GRANT EXECUTE ON FUNCTION club.coach_lessons(int,int,timestamptz) TO club_runtime;
