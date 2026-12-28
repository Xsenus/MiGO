-- Checked by the observer in a read-only transaction. Only the closed D4 fixture uses this graph.
-- A result must include the complete original booking, not just a receipt with plausible identifiers.
WITH effects AS (
    SELECT r.tenant_id, r.venue_id, r.command_key, a.kind, a.resource_id,
           v.revoked_at IS NOT NULL AS session_revoked, p.revoked_at IS NOT NULL AS permission_revoked
    FROM migo_d4_confirm.receipt r
    JOIN migo_booking.booking b ON (b.tenant_id,b.id,b.current_snapshot_id) =
        (r.tenant_id,r.booking_id,r.snapshot_id)
    JOIN migo_booking.booking_snapshot s ON (s.tenant_id,s.booking_id,s.id,s.venue_id) =
        (r.tenant_id,r.booking_id,r.snapshot_id,r.venue_id)
    JOIN migo_booking.snapshot_requirement q ON (q.tenant_id,q.booking_id,q.snapshot_id,q.venue_id,q.game) =
        (s.tenant_id,s.booking_id,s.id,s.venue_id,s.game)
    JOIN migo_booking.allocation a ON (a.tenant_id,a.booking_id,a.snapshot_id,a.venue_id,a.requirement_id,a.kind,a.during) =
        (q.tenant_id,q.booking_id,q.snapshot_id,q.venue_id,q.id,q.kind,q.during)
    JOIN migo_d4_confirm.venue_permission p ON (p.tenant_id,p.principal_id,p.venue_id) =
        (r.tenant_id,r.principal_id,r.venue_id)
    JOIN migo_session_store.verified_session v ON (v.tenant_id,v.account_id,v.admission_id) =
        (p.tenant_id,p.principal_id,p.admission_id)
    WHERE r.operation='confirm_booking' AND r.principal_id='30000000-0000-0000-0000-000000000006'
      AND p.admission_id='70000000-0000-0000-0000-000000000006'
      AND v.session_id=CASE WHEN r.tenant_id='10000000-0000-0000-0000-000000000001'
            THEN '50000000-0000-0000-0000-000000000006'::uuid ELSE '50000000-0000-0000-0000-000000000016'::uuid END
      AND s.version=1 AND b.state='confirmed' AND a.state='confirmed'
      AND s.coach_required=(r.command_key='fixture-d4-shared-key')
      AND s.game='[2042-02-06 10:00:00+00,2042-02-06 11:00:00+00)'::tstzrange
      AND ((q.kind='court' AND q.buffer_before_seconds=60 AND q.buffer_after_seconds=120
            AND a.during='[2042-02-06 09:59:00+00,2042-02-06 11:02:00+00)'::tstzrange)
        OR (q.kind='coach' AND q.buffer_before_seconds=30 AND q.buffer_after_seconds=0
            AND a.during='[2042-02-06 09:59:30+00,2042-02-06 11:00:00+00)'::tstzrange))
), guarded AS (
    SELECT oid, relowner, relrowsecurity, relforcerowsecurity
    FROM pg_class WHERE relnamespace IN ('migo_booking'::regnamespace,'migo_d4_confirm'::regnamespace)
        AND relkind='r'
)
SELECT jsonb_build_object(
    'effects', (SELECT jsonb_agg(jsonb_build_array(tenant_id,venue_id,command_key,kind,resource_id,
                          session_revoked,permission_revoked) ORDER BY tenant_id,venue_id,kind DESC) FROM effects),
    'guards', (SELECT count(*)=6 AND bool_and(relrowsecurity AND relforcerowsecurity
                          AND relowner='migo_owner'::regrole) FROM guarded)
        AND EXISTS (SELECT FROM pg_constraint WHERE conrelid='migo_d4_confirm.receipt'::regclass
                    AND conname='d4_receipt_exact_snapshot' AND contype='f' AND convalidated
                    AND condeferrable AND condeferred AND confrelid='migo_booking.booking_snapshot'::regclass)
        AND (SELECT array_agg(c.conname::text ORDER BY c.conname) =
                ARRAY['d3_active_is_current','d3_coach_required','d3_court_required','d3_current_snapshot','d3_requirement_filled']
             FROM pg_constraint c JOIN guarded g ON g.oid=c.conrelid
             WHERE c.connamespace='migo_booking'::regnamespace AND c.contype='f'
               AND c.convalidated AND c.condeferrable AND c.condeferred)
        AND EXISTS (SELECT FROM pg_constraint c JOIN pg_index i ON i.indexrelid=c.conindid
                    WHERE c.conrelid='migo_booking.allocation'::regclass AND c.conname='d3_no_overlap'
                      AND c.contype='x' AND i.indisvalid AND i.indisready AND i.indisexclusion)
        AND NOT EXISTS (SELECT FROM pg_trigger t JOIN guarded g ON g.oid=t.tgrelid
                        WHERE t.tgenabled NOT IN ('O','A'))
        AND (SELECT count(*)=7 FROM pg_trigger t JOIN guarded g ON g.oid=t.tgrelid
             WHERE NOT t.tgisinternal AND t.tgname IN ('d3_immutable','d4_revoke_only',
                                                     'd4_keep_permission_history','d4_receipt_immutable'))
)
