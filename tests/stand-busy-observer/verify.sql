-- Independent effective allow-list over all stand relations, including implicit and PUBLIC rights.
WITH actors AS (
    SELECT * FROM pg_authid WHERE rolname IN
        ('migo_busy_a1','migo_busy_a2','migo_busy_b','migo_busy_short','migo_busy_guard')
), schemas AS (
    SELECT oid,nspname FROM pg_namespace WHERE left(nspname,5)='migo_' OR nspname='public'
), relations AS (
    SELECT c.oid,n.nspname||'.'||c.relname AS label,c.relowner,c.relrowsecurity,c.relforcerowsecurity
    FROM pg_class c JOIN schemas n ON n.oid=c.relnamespace WHERE c.relkind IN ('r','p','v','m','f')
), expected(label,cols,scope) AS (VALUES
    ('migo_session_store.membership_admission','tenant_id account_id admission_id admitted_at revoked_at','subject'),
    ('migo_session_store.verified_session','tenant_id account_id admission_id session_id starts_at expires_at revoked_at','subject'),
    ('migo_d2_scope.venue_admission','tenant_id account_id admission_id venue_id','subjectPlace'),
    ('migo_c1_read.tenant_state','tenant_id enabled','tenant'),
    ('migo_c1_read.venue_grant','tenant_id venue_id account_id active','subjectPlace'),
    ('migo_c1_read.venue_calendar_projection','tenant_id venue_id','venue'),
    ('migo_d6b2_fixture.permit','tenant_id venue_id account_id admission_id','subjectPlace'),
    ('migo_catalog.venue','tenant_id id timezone_name','place'),
    ('migo_catalog.resource_venue','tenant_id venue_id resource_id kind','resource'),
    ('migo_booking.booking','tenant_id id current_snapshot_id state expires_at holder_venue_id','holder'),
    ('migo_booking.booking_snapshot','tenant_id booking_id id venue_id coach_required game','venue'),
    ('migo_booking.snapshot_requirement','tenant_id booking_id snapshot_id id venue_id kind game buffer_before_seconds buffer_after_seconds during','venue'),
    ('migo_booking.allocation','tenant_id booking_id snapshot_id requirement_id venue_id kind resource_id during state','resource'),
    ('migo_d5_availability.publication','tenant_id venue_id revision','venue'),
    ('migo_d5_availability.edition','tenant_id venue_id revision zone_name valid_from valid_until horizon','venue'),
    ('migo_d5_availability.resource_scope','tenant_id venue_id revision resource_id open_count break_count closed_count','court'),
    ('migo_d5_availability.effective_window','tenant_id venue_id revision resource_id kind ordinal span','court')
), grants AS (
    SELECT a.rolname,r.label,k,att.attname::text AS col
    FROM actors a CROSS JOIN relations r JOIN pg_attribute att ON att.attrelid=r.oid
    CROSS JOIN unnest(ARRAY['SELECT','INSERT','UPDATE','REFERENCES','SELECT WITH GRANT OPTION']) k
    WHERE att.attnum<>0 AND NOT att.attisdropped AND has_column_privilege(a.oid,r.oid,att.attnum,k)
), required AS (
    SELECT 'migo_busy_guard'::name,label,'SELECT',unnest(string_to_array(cols,' ')) FROM expected
), policies AS (
    SELECT r.label,p.polname,p.polcmd,p.polroles,p.polpermissive,p.polwithcheck IS NULL AS read_only,r.relrowsecurity AND r.relforcerowsecurity AS forced,
           pg_get_expr(p.polqual,p.polrelid,true) AS predicate
    FROM pg_policy p JOIN relations r ON r.oid=p.polrelid
    WHERE (0::oid=ANY(p.polroles) OR p.polroles && ARRAY(SELECT oid FROM actors))
      AND r.label IN (SELECT label FROM expected)
)
SELECT
    (SELECT count(*)=5 AND bool_and(NOT (rolsuper OR rolcanlogin OR rolcreatedb OR rolcreaterole OR rolinherit
          OR rolreplication OR rolbypassrls OR has_database_privilege(oid,current_database(),'CONNECT,TEMP,CREATE'))
          AND rolpassword IS NULL) FROM actors)
    AND NOT EXISTS (SELECT FROM pg_roles WHERE left(rolname,5)='migo_' AND rolname NOT IN
                    (SELECT rolname FROM actors) AND rolname<>'migo_owner' AND NOT rolsuper AND has_schema_privilege(oid,'migo_busy','USAGE,CREATE'))
    AND NOT EXISTS (SELECT FROM pg_stat_activity WHERE usename IN (SELECT rolname FROM actors))
    AND NOT EXISTS (SELECT FROM pg_auth_members m JOIN actors a ON a.oid IN (m.roleid,m.member))
    AND NOT EXISTS (SELECT FROM actors a CROSS JOIN relations r WHERE r.relowner=a.oid
           OR has_table_privilege(a.oid,r.oid,'SELECT,INSERT,UPDATE,DELETE,TRUNCATE,REFERENCES,TRIGGER,MAINTAIN'))
    AND NOT EXISTS ((TABLE grants EXCEPT TABLE required) UNION ALL (TABLE required EXCEPT TABLE grants))
    AND NOT EXISTS (SELECT FROM actors a CROSS JOIN schemas n WHERE has_schema_privilege(a.oid,n.oid,'CREATE')
           OR has_schema_privilege(a.oid,n.oid,'USAGE') IS DISTINCT FROM
              (n.nspname='migo_busy' OR a.rolname='migo_busy_guard'
                   AND n.nspname IN (SELECT split_part(label,'.',1) FROM expected)))
    AND NOT EXISTS (SELECT FROM actors a CROSS JOIN pg_proc f JOIN schemas n ON n.oid=f.pronamespace
           WHERE has_function_privilege(a.oid,f.oid,'EXECUTE') IS DISTINCT FROM
              (n.nspname='migo_busy' AND (a.rolname='migo_busy_guard' OR f.oid='migo_busy.observe()'::regprocedure)))
    AND (SELECT count(*)=7 AND bool_and(f.proowner='migo_busy_guard'::regrole AND f.prosecdef=(f.proname='observe')
         AND f.proconfig=CASE WHEN f.proname='observe' THEN ARRAY['search_path=pg_catalog, pg_temp','lock_timeout=3500ms']
                              ELSE ARRAY['search_path=pg_catalog, pg_temp'] END
         AND NOT EXISTS (SELECT FROM aclexplode(coalesce(f.proacl,acldefault('f',f.proowner))) g WHERE g.grantee=0))
         FROM pg_proc f WHERE f.pronamespace='migo_busy'::regnamespace)
    AND (SELECT count(*)=17 AND count(DISTINCT label)=17
         AND bool_and(forced AND polname='busy_read' AND polcmd='r' AND polpermissive AND read_only
             AND polroles=ARRAY['migo_busy_guard'::regrole::oid]
             AND predicate='tenant_id = migo_busy.tenant()' ||
               CASE scope
                 WHEN 'tenant' THEN ''
                 WHEN 'subject' THEN ' AND account_id = ''30000000-0000-0000-0000-000000000006''::uuid'
                 WHEN 'subjectPlace' THEN ' AND account_id = ''30000000-0000-0000-0000-000000000006''::uuid AND venue_id = migo_busy.venue()'
                 WHEN 'venue' THEN ' AND venue_id = migo_busy.venue()'
                 WHEN 'place' THEN ' AND id = migo_busy.venue()'
                 WHEN 'holder' THEN ' AND holder_venue_id = migo_busy.venue()'
                 WHEN 'resource' THEN ' AND venue_id = migo_busy.venue() AND (resource_id = ANY (ARRAY[migo_busy.court(), ''30000000-0000-0000-0000-000000000003''::uuid]))'
                 WHEN 'court' THEN ' AND venue_id = migo_busy.venue() AND resource_id = migo_busy.court()'
                 ELSE 'unexpected' END)
         FROM policies JOIN expected USING (label))
    AND (SELECT count(*)=10 AND bool_and(convalidated) FROM pg_constraint
         WHERE connamespace='migo_booking'::regnamespace AND conname IN ('d3_exact_requirement','d3_current_snapshot',
           'd3_court_required','d3_coach_required','d3_requirement_filled','d3_resource_placement','d3_typed_resource',
           'd6_allocation_follows_booking','d6b2_holder_exact_snapshot','d3_no_overlap'))
    AND EXISTS (SELECT FROM pg_constraint k JOIN pg_index i ON i.indexrelid=k.conindid
        JOIN pg_class x ON x.oid=i.indexrelid JOIN pg_am m ON m.oid=x.relam
        WHERE k.conrelid='migo_booking.allocation'::regclass AND k.conname='d3_no_overlap'
          AND k.contype='x' AND i.indisvalid AND i.indisready AND m.amname='gist')
    AND NOT EXISTS (SELECT FROM pg_trigger t JOIN relations r ON r.oid=t.tgrelid
        WHERE r.label IN (SELECT label FROM expected) AND t.tgenabled<>'O');
