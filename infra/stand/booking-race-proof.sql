-- Только одноразовая схема проверки. Не миграция продукта и не финансовая книга.
CREATE SCHEMA booking_race;
CREATE EXTENSION btree_gist WITH SCHEMA booking_race;

CREATE TABLE booking_race.booking (
    tenant_id uuid NOT NULL, id integer NOT NULL, current_snapshot integer NOT NULL CHECK (current_snapshot>0),
    state text NOT NULL DEFAULT 'confirmed' CHECK (state IN ('held','confirmed','expired','cancelled')),
    expires_at timestamptz CHECK (expires_at IS NULL OR isfinite(expires_at)),
    court_kind text GENERATED ALWAYS AS ('court'::text) STORED,
    coach_kind text GENERATED ALWAYS AS ('coach'::text) STORED,
    expected_allocation_state text GENERATED ALWAYS AS
        (CASE WHEN state IN ('expired','cancelled') THEN 'released'::text ELSE state END) STORED,
    PRIMARY KEY (tenant_id,id),
    UNIQUE (tenant_id,id,current_snapshot,expected_allocation_state),
    CHECK (state NOT IN ('held','expired') OR expires_at IS NOT NULL)
);

CREATE TABLE booking_race.snapshot (
    tenant_id uuid NOT NULL, booking_id integer NOT NULL, id integer NOT NULL CHECK (id>0),
    venue_id uuid NOT NULL, court_id uuid NOT NULL, coach_id uuid NOT NULL, during tstzrange NOT NULL,
    court_kind text GENERATED ALWAYS AS ('court'::text) STORED,
    coach_kind text GENERATED ALWAYS AS ('coach'::text) STORED,
    PRIMARY KEY (tenant_id,booking_id,id),
    UNIQUE (tenant_id,booking_id,id,venue_id,court_id,during),
    UNIQUE (tenant_id,booking_id,id,venue_id,coach_id,during),
    CHECK (court_id <> coach_id),
    CHECK (NOT isempty(during) AND NOT lower_inf(during) AND NOT upper_inf(during)
           AND isfinite(lower(during)) AND isfinite(upper(during))
           AND lower_inc(during) AND NOT upper_inc(during)),
    FOREIGN KEY (tenant_id,booking_id) REFERENCES booking_race.booking(tenant_id,id),
    CONSTRAINT race_court_placement FOREIGN KEY (tenant_id,venue_id,court_id)
        REFERENCES migo_catalog.resource_venue(tenant_id,venue_id,resource_id),
    CONSTRAINT race_coach_placement FOREIGN KEY (tenant_id,venue_id,coach_id)
        REFERENCES migo_catalog.resource_venue(tenant_id,venue_id,resource_id),
    FOREIGN KEY (tenant_id,court_id,court_kind) REFERENCES migo_catalog.resource(tenant_id,id,kind),
    FOREIGN KEY (tenant_id,coach_id,coach_kind) REFERENCES migo_catalog.resource(tenant_id,id,kind)
);

CREATE TABLE booking_race.allocation (
    tenant_id uuid NOT NULL, booking_id integer NOT NULL, snapshot_id integer NOT NULL,
    venue_id uuid NOT NULL, resource_id uuid NOT NULL, kind text NOT NULL, during tstzrange NOT NULL,
    state text NOT NULL DEFAULT 'confirmed' CHECK (state IN ('held','confirmed','released')),
    active_snapshot integer GENERATED ALWAYS AS (CASE WHEN state IN ('held','confirmed') THEN snapshot_id END) STORED,
    active_state text GENERATED ALWAYS AS (CASE WHEN state IN ('held','confirmed') THEN state END) STORED,
    court_id uuid GENERATED ALWAYS AS (CASE WHEN kind='court' THEN resource_id END) STORED,
    coach_id uuid GENERATED ALWAYS AS (CASE WHEN kind='coach' THEN resource_id END) STORED,
    PRIMARY KEY (tenant_id,booking_id,snapshot_id,kind),
    UNIQUE (tenant_id,booking_id,snapshot_id,kind,state),
    CHECK (kind IN ('court','coach')),
    FOREIGN KEY (tenant_id,booking_id,snapshot_id)
        REFERENCES booking_race.snapshot(tenant_id,booking_id,id),
    CONSTRAINT race_exact_court FOREIGN KEY (tenant_id,booking_id,snapshot_id,venue_id,court_id,during)
        REFERENCES booking_race.snapshot(tenant_id,booking_id,id,venue_id,court_id,during),
    CONSTRAINT race_exact_coach FOREIGN KEY (tenant_id,booking_id,snapshot_id,venue_id,coach_id,during)
        REFERENCES booking_race.snapshot(tenant_id,booking_id,id,venue_id,coach_id,during),
    FOREIGN KEY (tenant_id,venue_id,resource_id)
        REFERENCES migo_catalog.resource_venue(tenant_id,venue_id,resource_id),
    CONSTRAINT race_allocation_state FOREIGN KEY (tenant_id,booking_id,active_snapshot,active_state)
        REFERENCES booking_race.booking(tenant_id,id,current_snapshot,expected_allocation_state) DEFERRABLE INITIALLY DEFERRED,
    -- Освобождённая история не занимает слот, площадка не разделяет тренера.
    CONSTRAINT race_no_overlap EXCLUDE USING gist (
        tenant_id booking_race.gist_uuid_ops WITH =, resource_id booking_race.gist_uuid_ops WITH =, during WITH &&
    ) WHERE (state IN ('held','confirmed'))
);

CREATE TABLE booking_race.fixture_payment_outcome (
    tenant_id uuid NOT NULL, event_id integer NOT NULL, booking_id integer NOT NULL, snapshot_id integer NOT NULL,
    disposition text NOT NULL CHECK (disposition IN ('confirmed','requires_reconciliation')),
    PRIMARY KEY (tenant_id,event_id),
    FOREIGN KEY (tenant_id,booking_id,snapshot_id) REFERENCES booking_race.snapshot(tenant_id,booking_id,id)
);

-- Отдельная пара claim/receipt только для проверки идемпотентности. Claim без результата нельзя закоммитить.
CREATE SEQUENCE booking_race.fixture_command_booking_id AS integer START WITH 1000;
CREATE TABLE booking_race.fixture_command_claim (
    tenant_id uuid NOT NULL, actor_id uuid NOT NULL, operation text NOT NULL,
    command_key text COLLATE "C" NOT NULL CHECK (command_key ~ '^[A-Za-z0-9_-]{1,64}$'),
    fingerprint bytea NOT NULL CHECK (octet_length(fingerprint)=32),
    PRIMARY KEY (tenant_id,actor_id,operation,command_key),
    FOREIGN KEY (tenant_id) REFERENCES migo_catalog.tenant(id),
    CHECK (operation IN ('confirm_pair','fixture_other'))
);

CREATE TABLE booking_race.fixture_command_receipt (
    tenant_id uuid NOT NULL, actor_id uuid NOT NULL, operation text NOT NULL,
    command_key text COLLATE "C" NOT NULL,
    outcome text NOT NULL, booking_id integer, snapshot_id integer,
    PRIMARY KEY (tenant_id,actor_id,operation,command_key),
    CONSTRAINT fixture_claim_required FOREIGN KEY (tenant_id,actor_id,operation,command_key)
        REFERENCES booking_race.fixture_command_claim(tenant_id,actor_id,operation,command_key),
    FOREIGN KEY (tenant_id,booking_id,snapshot_id) REFERENCES booking_race.snapshot(tenant_id,booking_id,id),
    CHECK ((outcome='confirmed' AND booking_id IS NOT NULL AND snapshot_id IS NOT NULL)
        OR (outcome='busy' AND booking_id IS NULL AND snapshot_id IS NULL))
);

ALTER TABLE booking_race.fixture_command_claim ADD CONSTRAINT fixture_terminal_required
    FOREIGN KEY (tenant_id,actor_id,operation,command_key)
    REFERENCES booking_race.fixture_command_receipt(tenant_id,actor_id,operation,command_key) DEFERRABLE INITIALLY DEFERRED;

ALTER TABLE booking_race.booking
    ADD CONSTRAINT race_current_snapshot FOREIGN KEY (tenant_id,id,current_snapshot)
        REFERENCES booking_race.snapshot(tenant_id,booking_id,id) DEFERRABLE INITIALLY DEFERRED,
    ADD CONSTRAINT race_current_court_state FOREIGN KEY (tenant_id,id,current_snapshot,court_kind,expected_allocation_state)
        REFERENCES booking_race.allocation(tenant_id,booking_id,snapshot_id,kind,state) DEFERRABLE INITIALLY DEFERRED,
    ADD CONSTRAINT race_current_coach_state FOREIGN KEY (tenant_id,id,current_snapshot,coach_kind,expected_allocation_state)
        REFERENCES booking_race.allocation(tenant_id,booking_id,snapshot_id,kind,state) DEFERRABLE INITIALLY DEFERRED;
ALTER TABLE booking_race.snapshot
    ADD CONSTRAINT race_complete_court FOREIGN KEY (tenant_id,booking_id,id,court_kind)
        REFERENCES booking_race.allocation(tenant_id,booking_id,snapshot_id,kind) DEFERRABLE INITIALLY DEFERRED,
    ADD CONSTRAINT race_complete_coach FOREIGN KEY (tenant_id,booking_id,id,coach_kind)
        REFERENCES booking_race.allocation(tenant_id,booking_id,snapshot_id,kind) DEFERRABLE INITIALLY DEFERRED;
