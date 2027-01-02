-- READ ONLY. Verify the source independently before using it as a reference for the copy.
WITH ids AS (
    SELECT '10000000-0000-0000-0000-000000000001'::uuid a, '10000000-0000-0000-0000-000000000002'::uuid b,
           '20000000-0000-0000-0000-000000000001'::uuid site1, '20000000-0000-0000-0000-000000000002'::uuid site2,
           '30000000-0000-0000-0000-000000000001'::uuid court, '30000000-0000-0000-0000-000000000003'::uuid coach,
           '30000000-0000-0000-0000-000000000006'::uuid actor, '70000000-0000-0000-0000-000000000006'::uuid admission
), service_windows AS (
    -- The second A1 release changes the service only. Its windows must be identical on both databases.
    SELECT w.revision, to_jsonb(w) - 'revision' AS fact
    FROM migo_d5_availability.effective_window w CROSS JOIN ids i
    WHERE w.tenant_id=i.a AND w.venue_id=i.site1 AND w.revision IN (1,2)
), guarded AS (
    SELECT oid, relowner, relrowsecurity, relforcerowsecurity, relnamespace
    FROM pg_class WHERE relkind='r' AND relnamespace IN
        ('migo_booking'::regnamespace,'migo_d4_confirm'::regnamespace,'migo_d5_availability'::regnamespace)
), confirmed AS (
    SELECT r.tenant_id,r.command_key,x.kind,x.resource_id,x.during,q.game,q.buffer_before_seconds,q.buffer_after_seconds
    FROM migo_d4_confirm.receipt r
    JOIN migo_booking.booking b ON (b.tenant_id,b.id,b.current_snapshot_id)=(r.tenant_id,r.booking_id,r.snapshot_id)
    JOIN migo_booking.allocation x ON (x.tenant_id,x.booking_id,x.snapshot_id,x.venue_id)=
        (r.tenant_id,r.booking_id,r.snapshot_id,r.venue_id)
    JOIN migo_booking.snapshot_requirement q ON (q.tenant_id,q.booking_id,q.snapshot_id,q.id,q.kind)=
        (x.tenant_id,x.booking_id,x.snapshot_id,x.requirement_id,x.kind)
    CROSS JOIN ids i
    WHERE b.state='confirmed' AND x.state='confirmed' AND r.principal_id=i.actor AND r.venue_id=i.site1
), wanted AS (
    -- A and B use the same absolute time and command key for the original pair.
    SELECT tenant,'fixture-d5-confirmed' AS command_key,kind,resource,
           occupied, '[2044-01-15 08:05:00+00,2044-01-15 08:50:00+00)'::tstzrange, pre, post
    FROM ids CROSS JOIN LATERAL (VALUES (a),(b)) t(tenant)
             CROSS JOIN LATERAL (VALUES
               ('court',court,'[2044-01-15 08:00:00+00,2044-01-15 09:00:00+00)'::tstzrange,300,600),
               ('coach',coach,'[2044-01-15 08:03:00+00,2044-01-15 08:53:00+00)'::tstzrange,120,180)
             ) r(kind,resource,occupied,pre,post)
    UNION ALL SELECT a,'fixture-d5-pause','court',court,'[2044-01-15 09:00:00+00,2044-01-15 09:30:00+00)',
                     '[2044-01-15 09:00:00+00,2044-01-15 09:30:00+00)',0,0 FROM ids
    UNION ALL SELECT b,'fixture-d5-hold-companion','court',court,'[2044-01-15 18:00:00+00,2044-01-15 19:00:00+00)',
                     '[2044-01-15 18:00:00+00,2044-01-15 19:00:00+00)',0,0 FROM ids
    UNION ALL SELECT b,'fixture-d5-west',kind,resource,occupied,
                     '[2044-01-15 14:05:00+00,2044-01-15 14:50:00+00)'::tstzrange,pre,post
    FROM ids CROSS JOIN LATERAL (VALUES
        ('court',court,'[2044-01-15 14:00:00+00,2044-01-15 15:00:00+00)'::tstzrange,300,600),
        ('coach',coach,'[2044-01-15 14:03:00+00,2044-01-15 14:53:00+00)'::tstzrange,120,180)
    ) r(kind,resource,occupied,pre,post)
)
SELECT jsonb_build_object(
    -- Compare the original and the restored table to the same independent PG18 contract.
    -- A valid FK name and target alone say nothing about the columns in that key.
    'priceConstraints', (
        SELECT jsonb_agg(jsonb_build_array(c.conname,c.contype,
                   CASE WHEN c.contype='c' THEN pg_get_expr(c.conbin,c.conrelid,true)
                        ELSE pg_get_constraintdef(c.oid,false) END,
                   c.conenforced,c.convalidated,c.condeferrable,c.condeferred,
                   CASE WHEN c.contype IN ('p','f') THEN
                       i.indisvalid AND i.indisready AND i.indislive AND i.indisunique AND i.indimmediate
                       AND i.indnkeyatts=4 AND i.indpred IS NULL AND i.indexprs IS NULL
                       AND CASE WHEN c.contype='p' THEN i.indrelid=c.conrelid AND i.indisprimary
                                ELSE i.indrelid=c.confrelid END END)
                   ORDER BY c.conname COLLATE "C")
        FROM pg_constraint c LEFT JOIN pg_index i ON i.indexrelid=c.conindid
        WHERE c.conrelid='migo_d5_availability.service_price'::regclass AND c.contype<>'n'
    ),
    'priceColumns', (
        SELECT jsonb_agg(jsonb_build_array(a.attname,a.atttypid::regtype::text,a.attnotnull,a.atthasdef,
                          CASE WHEN a.attcollation<>0 THEN a.attcollation='pg_catalog."C"'::regcollation END)
                          ORDER BY a.attnum)
        FROM pg_attribute a WHERE a.attrelid='migo_d5_availability.service_price'::regclass
          AND a.attnum>0 AND NOT a.attisdropped
    ),
    'pricePolicies', (
        SELECT jsonb_agg(jsonb_build_array(p.polname,p.polcmd,p.polpermissive,
                 ARRAY(SELECT pg_get_userbyid(r) FROM unnest(p.polroles) r ORDER BY 1),
                 pg_get_expr(p.polqual,p.polrelid,true),pg_get_expr(p.polwithcheck,p.polrelid,true))
                 ORDER BY p.polname COLLATE "C")
        FROM pg_policy p WHERE p.polrelid='migo_d5_availability.service_price'::regclass
    ),
    'guards',
    NOT EXISTS (SELECT * FROM wanted EXCEPT ALL SELECT * FROM confirmed)
    AND NOT EXISTS (SELECT * FROM confirmed EXCEPT ALL SELECT * FROM wanted)
    AND (SELECT count(*)=1 AND bool_and(x.tenant_id=i.b AND x.venue_id=i.site1 AND x.resource_id=i.court
            AND x.during='[2044-01-15 18:00:00+00,2044-01-15 19:00:00+00)'::tstzrange AND h.state='expired')
         FROM migo_booking.allocation x JOIN migo_booking.booking h
           ON (h.tenant_id,h.id,h.current_snapshot_id)=(x.tenant_id,x.booking_id,x.snapshot_id)
         CROSS JOIN ids i WHERE x.state='released')
    AND (SELECT count(*)=4 AND count(*) FILTER (WHERE v.tenant_id=i.a AND v.revoked_at IS NOT NULL
                                 AND v.session_id IN ('50000000-0000-0000-0000-000000000706',
                                                      '50000000-0000-0000-0000-000000000716'))=2
            AND count(*) FILTER (WHERE v.tenant_id=i.a AND v.revoked_at IS NULL
                                 AND v.session_id='50000000-0000-0000-0000-000000000006')=1
            AND count(*) FILTER (WHERE v.tenant_id=i.b AND v.revoked_at IS NULL
                                 AND v.session_id='50000000-0000-0000-0000-000000000016')=1
         FROM migo_session_store.verified_session v CROSS JOIN ids i
         WHERE v.account_id=i.actor AND v.admission_id=i.admission)
    AND EXISTS (SELECT FROM migo_meta."__AvailabilityPolicyMigrationsHistory"
                WHERE "MigrationId"='20261217000300_AvailabilityPolicyBaseline')
    AND (SELECT count(*)=12 FROM service_windows)
    AND NOT EXISTS (SELECT fact FROM service_windows WHERE revision=1
                    EXCEPT ALL SELECT fact FROM service_windows WHERE revision=2)
    AND NOT EXISTS (SELECT fact FROM service_windows WHERE revision=2
                    EXCEPT ALL SELECT fact FROM service_windows WHERE revision=1)
    AND (SELECT count(*)=22 AND bool_and(e.zone_name = CASE
              WHEN e.tenant_id=i.a AND e.venue_id=i.site2 AND e.revision=7 THEN 'UTC' ELSE v.timezone_name END
              AND e.horizon=tstzrange(timestamp '2044-01-15' AT TIME ZONE v.timezone_name,
                                     timestamp '2044-01-16' AT TIME ZONE v.timezone_name,'[)'))
         FROM migo_d5_availability.edition e JOIN migo_catalog.venue v
           ON (e.tenant_id,e.venue_id)=(v.tenant_id,v.id) CROSS JOIN ids i)
    AND (SELECT count(*)=11 AND bool_and(relrowsecurity AND relforcerowsecurity AND relowner='migo_owner'::regrole)
         FROM guarded)
    AND EXISTS (SELECT FROM pg_constraint WHERE conrelid='migo_d5_availability.service_price'::regclass
                AND conname='d5_price_receipt' AND convalidated AND contype='f'
                AND confrelid='migo_d4_confirm.receipt'::regclass)
    AND EXISTS (SELECT FROM pg_trigger WHERE tgrelid='migo_d5_availability.service_price'::regclass
                AND tgname='d5_price_immutable' AND tgenabled='O' AND tgtype=27 AND tgqual IS NULL
                AND tgfoid='migo_booking.reject_existing_change()'::regprocedure)
    AND (SELECT count(*)=2 AND bool_and(polroles=ARRAY['migo_d4_writer'::regrole::oid] AND
                  ((polname='d5_price_read' AND polcmd='r' AND polqual IS NOT NULL)
                   OR (polname='d5_price_append' AND polcmd='a' AND polwithcheck IS NOT NULL)))
         FROM pg_policy WHERE polrelid='migo_d5_availability.service_price'::regclass)
    AND NOT EXISTS (SELECT FROM pg_roles WHERE rolname LIKE 'migo_%'
        AND rolname NOT IN ('migo_bootstrap','migo_d4_writer','migo_owner')
        AND has_any_column_privilege(oid,'migo_d5_availability.service_price','SELECT,INSERT,UPDATE,REFERENCES'))
    AND NOT EXISTS (SELECT FROM pg_trigger t JOIN guarded g ON g.oid=t.tgrelid WHERE t.tgenabled NOT IN ('O','A'))
    AND (SELECT count(DISTINCT t.tgrelid)=4 FROM pg_trigger t JOIN guarded g ON g.oid=t.tgrelid
         WHERE g.relnamespace='migo_d5_availability'::regnamespace AND t.tgname='d5_immutable'
           AND t.tgfoid='migo_d5_availability.protect_published()'::regprocedure AND NOT t.tgisinternal)
    AND EXISTS (SELECT FROM pg_constraint c JOIN pg_index i ON i.indexrelid=c.conindid
                WHERE c.conrelid='migo_booking.allocation'::regclass AND c.conname='d3_no_overlap'
                  AND c.contype='x' AND i.indisvalid AND i.indisready AND i.indisexclusion)
    AND (SELECT count(*)=2 FROM pg_constraint WHERE conrelid='migo_d4_confirm.receipt'::regclass
         AND conname IN ('d4_receipt_exact_snapshot','d6_receipt_requires_confirmed')
         AND contype='f' AND convalidated AND condeferrable AND condeferred)
)
