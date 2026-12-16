-- Только одноразовая схема проверки. Не миграция продукта. Нет hold/closure/audit/outbox.
CREATE SCHEMA booking_race;
CREATE EXTENSION btree_gist WITH SCHEMA booking_race;

CREATE TABLE booking_race.booking (
    tenant_id uuid NOT NULL, id integer NOT NULL, current_snapshot integer NOT NULL CHECK (current_snapshot=1),
    PRIMARY KEY (tenant_id,id)
);

CREATE TABLE booking_race.snapshot (
    tenant_id uuid NOT NULL, booking_id integer NOT NULL, id integer NOT NULL CHECK (id=1),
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
    court_id uuid GENERATED ALWAYS AS (CASE WHEN kind='court' THEN resource_id END) STORED,
    coach_id uuid GENERATED ALWAYS AS (CASE WHEN kind='coach' THEN resource_id END) STORED,
    PRIMARY KEY (tenant_id,booking_id,snapshot_id,kind),
    CHECK (kind IN ('court','coach')),
    FOREIGN KEY (tenant_id,booking_id,snapshot_id)
        REFERENCES booking_race.snapshot(tenant_id,booking_id,id),
    CONSTRAINT race_exact_court FOREIGN KEY (tenant_id,booking_id,snapshot_id,venue_id,court_id,during)
        REFERENCES booking_race.snapshot(tenant_id,booking_id,id,venue_id,court_id,during),
    CONSTRAINT race_exact_coach FOREIGN KEY (tenant_id,booking_id,snapshot_id,venue_id,coach_id,during)
        REFERENCES booking_race.snapshot(tenant_id,booking_id,id,venue_id,coach_id,during),
    FOREIGN KEY (tenant_id,venue_id,resource_id)
        REFERENCES migo_catalog.resource_venue(tenant_id,venue_id,resource_id),
    -- В этой вставочной фикстуре все строки активны (confirmed). Площадка не разделяет тренера.
    CONSTRAINT race_no_overlap EXCLUDE USING gist (
        tenant_id booking_race.gist_uuid_ops WITH =, resource_id booking_race.gist_uuid_ops WITH =, during WITH &&
    )
);

ALTER TABLE booking_race.booking
    ADD CONSTRAINT race_current_snapshot FOREIGN KEY (tenant_id,id,current_snapshot)
        REFERENCES booking_race.snapshot(tenant_id,booking_id,id) DEFERRABLE INITIALLY DEFERRED;
ALTER TABLE booking_race.snapshot
    ADD CONSTRAINT race_complete_court FOREIGN KEY (tenant_id,booking_id,id,court_kind)
        REFERENCES booking_race.allocation(tenant_id,booking_id,snapshot_id,kind) DEFERRABLE INITIALLY DEFERRED,
    ADD CONSTRAINT race_complete_coach FOREIGN KEY (tenant_id,booking_id,id,coach_kind)
        REFERENCES booking_race.allocation(tenant_id,booking_id,snapshot_id,kind) DEFERRABLE INITIALLY DEFERRED;
