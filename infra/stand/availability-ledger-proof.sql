-- Учебная модель инвариантов, не миграция и не команда записи.
BEGIN;
SELECT 1 / CASE WHEN current_database() = 'migo_stand' AND session_user = 'migo_bootstrap'
    AND current_user = session_user AND current_setting('migo.stand_run', true) = :'run'
    AND current_setting('listen_addresses') = '' AND inet_server_addr() IS NULL THEN 1 ELSE 0 END;
CREATE EXTENSION btree_gist WITH SCHEMA public;

CREATE TEMP TABLE pg_temp.aw_placement (
    tenant uuid, venue uuid, resource uuid, kind text,
    PRIMARY KEY (tenant,venue,resource,kind)
) ON COMMIT DROP;
INSERT INTO pg_temp.aw_placement
SELECT tenant,venue,resource,kind
FROM json_to_recordset(:'placements'::json) AS p(tenant uuid, venue uuid, resource uuid, kind text);

CREATE TEMP TABLE pg_temp.aw_snapshot (
    tenant uuid, venue uuid, booking integer, snapshot integer,
    court_alloc integer NOT NULL, coach_alloc integer NOT NULL,
    court_span tstzrange NOT NULL, coach_span tstzrange NOT NULL,
    court_kind text GENERATED ALWAYS AS ('court'::text) STORED,
    coach_kind text GENERATED ALWAYS AS ('coach'::text) STORED,
    required_state text GENERATED ALWAYS AS ('confirmed'::text) STORED,
    PRIMARY KEY (tenant,venue,booking,snapshot),
    UNIQUE (tenant,venue,booking,snapshot,court_kind,court_alloc,court_span),
    UNIQUE (tenant,venue,booking,snapshot,coach_kind,coach_alloc,coach_span)
) ON COMMIT DROP;

CREATE TEMP TABLE pg_temp.aw_closure (
    tenant uuid, venue uuid, closure integer, during tstzrange NOT NULL,
    PRIMARY KEY (tenant,venue,closure),
    UNIQUE (tenant,venue,closure,during)
) ON COMMIT DROP;

CREATE TEMP TABLE pg_temp.aw_closure_target (
    tenant uuid, venue uuid, closure integer, resource uuid,
    alloc integer NOT NULL, during tstzrange NOT NULL,
    required_state text GENERATED ALWAYS AS ('blocked'::text) STORED,
    PRIMARY KEY (tenant,venue,closure,resource),
    UNIQUE (tenant,venue,closure,resource,alloc,during),
    FOREIGN KEY (tenant,venue,closure,during) REFERENCES pg_temp.aw_closure(tenant,venue,closure,during)
) ON COMMIT DROP;

CREATE TEMP TABLE pg_temp.aw_ledger (
    tenant uuid NOT NULL, venue uuid NOT NULL, resource uuid NOT NULL, kind text NOT NULL,
    id integer NOT NULL, during tstzrange NOT NULL, state text NOT NULL,
    booking integer, snapshot integer, closure integer,
    active_court integer GENERATED ALWAYS AS
       (CASE WHEN booking IS NOT NULL AND kind='court' AND state IN ('held','confirmed') THEN id END) STORED,
    active_coach integer GENERATED ALWAYS AS
       (CASE WHEN booking IS NOT NULL AND kind='coach' AND state IN ('held','confirmed') THEN id END) STORED,
    active_closure integer GENERATED ALWAYS AS
       (CASE WHEN closure IS NOT NULL AND state='blocked' THEN id END) STORED,
    PRIMARY KEY (tenant,id),
    UNIQUE (tenant,venue,booking,snapshot,id,kind,state,during),
    UNIQUE (tenant,venue,closure,resource,id,state,during),
    CONSTRAINT aw_ledger_owner CHECK (
       (booking IS NOT NULL AND snapshot IS NOT NULL AND closure IS NULL AND state IN ('held','confirmed','released'))
       OR (booking IS NULL AND snapshot IS NULL AND closure IS NOT NULL AND state IN ('blocked','released'))
    ),
    CONSTRAINT aw_ledger_window CHECK (
       NOT isempty(during) AND NOT lower_inf(during) AND NOT upper_inf(during)
       AND isfinite(lower(during)) AND isfinite(upper(during)) AND lower_inc(during) AND NOT upper_inc(during)
    ),
    CONSTRAINT aw_ledger_placement FOREIGN KEY (tenant,venue,resource,kind)
       REFERENCES pg_temp.aw_placement(tenant,venue,resource,kind),
    CONSTRAINT aw_ledger_snapshot FOREIGN KEY (tenant,venue,booking,snapshot)
       REFERENCES pg_temp.aw_snapshot(tenant,venue,booking,snapshot),
    CONSTRAINT aw_ledger_closure FOREIGN KEY (tenant,venue,closure)
       REFERENCES pg_temp.aw_closure(tenant,venue,closure),
    -- MATCH SIMPLE отключает лишь неподходящую ветку. Активная строка обязана совпасть с точным объявленным комплектом.
    CONSTRAINT aw_ledger_expected_court FOREIGN KEY (tenant,venue,booking,snapshot,kind,active_court,during)
       REFERENCES pg_temp.aw_snapshot(tenant,venue,booking,snapshot,court_kind,court_alloc,court_span),
    CONSTRAINT aw_ledger_expected_coach FOREIGN KEY (tenant,venue,booking,snapshot,kind,active_coach,during)
       REFERENCES pg_temp.aw_snapshot(tenant,venue,booking,snapshot,coach_kind,coach_alloc,coach_span),
    CONSTRAINT aw_ledger_expected_target FOREIGN KEY (tenant,venue,closure,resource,active_closure,during)
       REFERENCES pg_temp.aw_closure_target(tenant,venue,closure,resource,alloc,during),
    CONSTRAINT aw_ledger_no_overlap EXCLUDE USING gist (tenant WITH =, resource WITH =, during WITH &&)
       WHERE (state IN ('held','confirmed','blocked'))
) ON COMMIT DROP;

-- Обратные FK — простой способ строго проверить комплект в этой двухресурсной фикстуре.
-- Это не спецификация способа проверки снимков, буферов или переходов состояний в MIGO-103.
ALTER TABLE pg_temp.aw_snapshot
    ADD CONSTRAINT aw_snapshot_court_complete FOREIGN KEY (tenant,venue,booking,snapshot,court_alloc,court_kind,required_state,court_span)
       REFERENCES pg_temp.aw_ledger(tenant,venue,booking,snapshot,id,kind,state,during) DEFERRABLE INITIALLY DEFERRED,
    ADD CONSTRAINT aw_snapshot_coach_complete FOREIGN KEY (tenant,venue,booking,snapshot,coach_alloc,coach_kind,required_state,coach_span)
       REFERENCES pg_temp.aw_ledger(tenant,venue,booking,snapshot,id,kind,state,during) DEFERRABLE INITIALLY DEFERRED;
ALTER TABLE pg_temp.aw_closure_target
    ADD CONSTRAINT aw_closure_complete FOREIGN KEY (tenant,venue,closure,resource,alloc,required_state,during)
       REFERENCES pg_temp.aw_ledger(tenant,venue,closure,resource,id,state,during) DEFERRABLE INITIALLY DEFERRED;

CREATE TEMP TABLE pg_temp.aw_keys ON COMMIT DROP AS SELECT :'club_a'::uuid a, :'club_b'::uuid b,
    :'site_a1'::uuid a1, :'site_a2'::uuid a2, :'court_a1'::uuid c1, :'court_a2'::uuid c2, :'coach'::uuid coach;

CREATE FUNCTION pg_temp.aw_pair(t uuid, v uuid, court uuid, coach uuid, b integer, s integer,
    base integer, span tstzrange, complete boolean DEFAULT true) RETURNS void LANGUAGE sql AS $pair$
    INSERT INTO pg_temp.aw_snapshot(tenant,venue,booking,snapshot,court_alloc,coach_alloc,court_span,coach_span)
    VALUES (t,v,b,s,base,base+1,span,span);
    INSERT INTO pg_temp.aw_ledger(tenant,venue,resource,kind,id,during,state,booking,snapshot)
    VALUES (t,v,court,'court',base,span,'confirmed',b,s);
    INSERT INTO pg_temp.aw_ledger(tenant,venue,resource,kind,id,during,state,booking,snapshot)
    SELECT t,v,coach,'coach',base+1,span,'confirmed',b,s WHERE complete;
$pair$;

CREATE FUNCTION pg_temp.aw_repair(t uuid, v uuid, court uuid, coach uuid, c integer,
    base integer, span tstzrange, complete boolean DEFAULT true) RETURNS void LANGUAGE sql AS $repair$
    INSERT INTO pg_temp.aw_closure (tenant,venue,closure,during) VALUES(t,v,c,span);
    INSERT INTO pg_temp.aw_closure_target (tenant,venue,closure,resource,alloc,during)
    VALUES(t,v,c,court,base,span), (t,v,c,coach,base+1,span);
    INSERT INTO pg_temp.aw_ledger(tenant,venue,resource,kind,id,during,state,closure)
    VALUES (t,v,court,'court',base,span,'blocked',c);
    INSERT INTO pg_temp.aw_ledger(tenant,venue,resource,kind,id,during,state,closure)
    SELECT t,v,coach,'coach',base+1,span,'blocked',c WHERE complete;
$repair$;

DO $proof$
DECLARE
    k record;
    test record;
    rejected_constraint text;
    booking_span constant tstzrange := '[2025-03-30 10:00+00,2025-03-30 11:00+00)';
    adjacent_span constant tstzrange := '[2025-03-30 11:00+00,2025-03-30 12:00+00)';
    repair_span constant tstzrange := '[2025-03-30 13:00+00,2025-03-30 14:00+00)';
    unused_span constant tstzrange := '[2025-03-30 15:00+00,2025-03-30 16:00+00)';
    single_span constant tstzrange := '[2025-03-30 17:00+00,2025-03-30 18:00+00)';
BEGIN
    SELECT * INTO STRICT k FROM pg_temp.aw_keys;
    PERFORM pg_temp.aw_pair(k.a,k.a1,k.c1,k.coach,1,1,10,booking_span);
    PERFORM pg_temp.aw_pair(k.b,k.a1,k.c1,k.coach,1,1,10,booking_span);
    PERFORM pg_temp.aw_pair(k.a,k.a2,k.c2,k.coach,2,2,20,adjacent_span);
    PERFORM pg_temp.aw_repair(k.a,k.a2,k.c2,k.coach,3,30,repair_span);
    -- Закрытие №4 объявляет только корт. Заголовок №5 без целей — лишь метаданные, не активность.
    INSERT INTO pg_temp.aw_closure (tenant,venue,closure,during)
    VALUES (k.a,k.a2,4,single_span), (k.a,k.a2,5,single_span);
    INSERT INTO pg_temp.aw_closure_target (tenant,venue,closure,resource,alloc,during)
    VALUES (k.a,k.a2,4,k.c2,40,single_span);
    INSERT INTO pg_temp.aw_ledger (tenant,venue,resource,kind,id,during,state,closure)
    VALUES (k.a,k.a2,k.c2,'court',40,single_span,'blocked',4);
    SET CONSTRAINTS ALL IMMEDIATE;

    -- Правильное назначение из каталога и свободное окно: отрицательный исход должен прийти
    -- именно от forward FK конкретного snapshot/target, а не от GiST или неверной площадки.
    FOR test IN SELECT * FROM (VALUES
        (k.a1,k.c1,'court',1,1,NULL::integer,unused_span,'confirmed','aw_ledger_expected_court'),
        (k.a1,k.coach,'coach',1,1,NULL,unused_span,'confirmed','aw_ledger_expected_coach'),
        (k.a2,k.coach,'coach',NULL,NULL,4,single_span,'blocked','aw_ledger_expected_target'),
        (k.a2,k.coach,'coach',NULL,NULL,5,single_span,'blocked','aw_ledger_expected_target')
    ) AS cases(venue,resource,kind,booking,snapshot,closure,span,state,expected) LOOP
        BEGIN
            INSERT INTO pg_temp.aw_ledger(tenant,venue,resource,kind,id,during,state,booking,snapshot,closure)
            VALUES(k.a,test.venue,test.resource,test.kind,100,test.span,test.state,test.booking,test.snapshot,test.closure);
            RAISE EXCEPTION 'Лишняя активная строка не привязана к объявленному комплекту: %', test.expected;
        EXCEPTION WHEN foreign_key_violation THEN
            GET STACKED DIAGNOSTICS rejected_constraint = CONSTRAINT_NAME;
            IF rejected_constraint IS DISTINCT FROM test.expected THEN RAISE; END IF;
        END;
    END LOOP;

    FOR test IN SELECT * FROM (VALUES
        (10,100,booking_span,'aw_ledger_expected_court'), (10,10,unused_span,'aw_ledger_expected_court'),
        (40,100,single_span,'aw_ledger_expected_target'), (40,40,unused_span,'aw_ledger_expected_target')
    ) AS cases(original,replacement,span,expected) LOOP
        BEGIN
            SET CONSTRAINTS ALL DEFERRED;
            UPDATE pg_temp.aw_ledger SET id=test.replacement,during=test.span WHERE tenant=k.a AND id=test.original;
            RAISE EXCEPTION 'Изменение ID/окна в обход объявленной цели неожиданно принято.';
        EXCEPTION WHEN foreign_key_violation THEN
            GET STACKED DIAGNOSTICS rejected_constraint = CONSTRAINT_NAME;
            IF rejected_constraint IS DISTINCT FROM test.expected THEN RAISE; END IF;
        END;
    END LOOP;

    -- Корт является первой допустимой строкой. Конфликт тренера в другой площадке
    -- должен откатить также корт, заголовок снимка или всё объявленное закрытие.
    FOR test IN SELECT * FROM (VALUES
        ('пара после брони', false, k.a2, k.c2, 90, booking_span),
        ('ремонт после брони', true, k.a2, k.c2, 91, booking_span),
        ('бронь после ремонта', false, k.a1, k.c1, 92, repair_span)
    ) AS cases(label,is_repair,venue,court,id,span) LOOP
        BEGIN
            SET CONSTRAINTS ALL DEFERRED;
            IF test.is_repair THEN
                PERFORM pg_temp.aw_repair(k.a,test.venue,test.court,k.coach,test.id,100,test.span);
            ELSE
                PERFORM pg_temp.aw_pair(k.a,test.venue,test.court,k.coach,test.id,test.id,100,test.span);
            END IF;
            RAISE EXCEPTION 'Конфликт второй строки неожиданно разрешён: %', test.label;
        EXCEPTION WHEN exclusion_violation THEN
            GET STACKED DIAGNOSTICS rejected_constraint = CONSTRAINT_NAME;
            IF rejected_constraint IS DISTINCT FROM 'aw_ledger_no_overlap' THEN RAISE; END IF;
        END;
    END LOOP;

    -- SET CONSTRAINTS проверяет те же отложенные FK, что и COMMIT, в пределах нашего savepoint.
    BEGIN
        SET CONSTRAINTS ALL DEFERRED;
        PERFORM pg_temp.aw_pair(k.a,k.a2,k.c2,k.coach,93,93,100,unused_span,false);
        SET CONSTRAINTS ALL IMMEDIATE;
        RAISE EXCEPTION 'Неполная пара неожиданно допустима.';
    EXCEPTION WHEN foreign_key_violation THEN
        GET STACKED DIAGNOSTICS rejected_constraint = CONSTRAINT_NAME;
        IF rejected_constraint IS DISTINCT FROM 'aw_snapshot_coach_complete' THEN RAISE; END IF;
    END;
    BEGIN
        SET CONSTRAINTS ALL DEFERRED;
        PERFORM pg_temp.aw_repair(k.a,k.a2,k.c2,k.coach,94,100,unused_span,false);
        SET CONSTRAINTS ALL IMMEDIATE;
        RAISE EXCEPTION 'Закрытие с неполным комплектом ресурсов неожиданно допустимо.';
    EXCEPTION WHEN foreign_key_violation THEN
        GET STACKED DIAGNOSTICS rejected_constraint = CONSTRAINT_NAME;
        IF rejected_constraint IS DISTINCT FROM 'aw_closure_complete' THEN RAISE; END IF;
    END;

    FOR test IN SELECT * FROM (VALUES
        (k.a,k.a1,k.coach,'coach',99,1,NULL::integer,unused_span,'aw_ledger_snapshot'), -- чужая бронь
        (k.a,k.a1,k.coach,'coach',1,99,NULL,unused_span,'aw_ledger_snapshot'),          -- другой снимок
        (k.a,k.a2,k.coach,'coach',1,1,NULL,unused_span,'aw_ledger_snapshot'),           -- другая площадка снимка
        (k.b,k.a1,k.coach,'coach',2,2,NULL,unused_span,'aw_ledger_snapshot'),           -- снимок только клуба A
        (k.a,k.a2,k.c1,'court',2,2,NULL,unused_span,'aw_ledger_placement'),             -- корт не на домашней площадке
        (k.a,k.a1,k.coach,'coach',NULL,NULL,3,repair_span,'aw_ledger_closure'),         -- закрытие другой площадки
        (k.a,k.a2,k.coach,'coach',2,2,3,repair_span,'aw_ledger_owner'),                 -- два источника
        (k.a,k.a2,k.coach,'coach',NULL,NULL,NULL,unused_span,'aw_ledger_owner')         -- нет источника
    ) AS cases(tenant,venue,resource,kind,booking,snapshot,closure,span,expected) LOOP
        BEGIN
            -- Освобождённая строка тоже обязана ссылаться на собственный исходный объект; EXCLUDE не заслоняет FK.
            INSERT INTO pg_temp.aw_ledger(tenant,venue,resource,kind,id,during,state,booking,snapshot,closure)
            VALUES(test.tenant,test.venue,test.resource,test.kind,100,test.span,'released',test.booking,test.snapshot,test.closure);
            RAISE EXCEPTION 'Неверный источник/связь неожиданно приняты: %', test.expected;
        EXCEPTION WHEN foreign_key_violation OR check_violation THEN
            GET STACKED DIAGNOSTICS rejected_constraint = CONSTRAINT_NAME;
            IF rejected_constraint IS DISTINCT FROM test.expected THEN RAISE; END IF;
        END;
    END LOOP;
END;
$proof$;

WITH expected_pair(tenant,venue,booking,snapshot,id,kind,state,during) AS (
    SELECT tenant,venue,booking,snapshot,court_alloc,court_kind,required_state,court_span FROM pg_temp.aw_snapshot
    UNION ALL
    SELECT tenant,venue,booking,snapshot,coach_alloc,coach_kind,required_state,coach_span FROM pg_temp.aw_snapshot
), actual_pair AS (
    SELECT tenant,venue,booking,snapshot,id,kind,state,during FROM pg_temp.aw_ledger WHERE state IN ('held','confirmed')
), expected_repair(tenant,venue,closure,resource,id,during) AS (
    SELECT tenant,venue,closure,resource,alloc,during FROM pg_temp.aw_closure_target
), actual_repair AS (
    SELECT tenant,venue,closure,resource,id,during FROM pg_temp.aw_ledger WHERE state='blocked'
)
SELECT json_build_object(
    'ledger_a', ARRAY(SELECT id FROM pg_temp.aw_ledger WHERE tenant = :'club_a' ORDER BY id),
    'ledger_b', ARRAY(SELECT id FROM pg_temp.aw_ledger WHERE tenant = :'club_b' ORDER BY id),
    'snapshots', (SELECT count(*) FROM pg_temp.aw_snapshot),
    'closures', (SELECT count(*) FROM pg_temp.aw_closure),
    'closure_targets', (SELECT count(*) FROM pg_temp.aw_closure_target),
    'empty_headers', ARRAY(SELECT c.closure FROM pg_temp.aw_closure c
       WHERE NOT EXISTS (SELECT FROM pg_temp.aw_closure_target t
                         WHERE (c.tenant,c.venue,c.closure)=(t.tenant,t.venue,t.closure))),
    'exact_pair_set', NOT EXISTS (
       (SELECT * FROM expected_pair EXCEPT SELECT * FROM actual_pair)
       UNION ALL (SELECT * FROM actual_pair EXCEPT SELECT * FROM expected_pair)),
    'exact_repair_set', NOT EXISTS (
       (SELECT * FROM expected_repair EXCEPT SELECT * FROM actual_repair)
       UNION ALL (SELECT * FROM actual_repair EXCEPT SELECT * FROM expected_repair))
);
ROLLBACK;
SELECT to_regclass('pg_temp.aw_ledger') IS NULL AND to_regclass('pg_temp.aw_snapshot') IS NULL
    AND to_regclass('pg_temp.aw_closure') IS NULL AND NOT EXISTS (SELECT FROM pg_extension WHERE extname='btree_gist');
