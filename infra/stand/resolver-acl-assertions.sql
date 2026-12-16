-- Инвентарь допустимых прав в конкретной лаборатории; не матрица production ролей.
WITH allowed AS (
    SELECT 'migo_probe_resolver'::regrole::oid AS resolver,
           'migo_probe_route_owner'::regrole::oid AS definer,
           'migo_api'::regrole::oid AS api,
           'migo_resolver_gate.resolve_tenant(text,text,text,text)'::regprocedure::oid AS entrypoint
),
checks(label, passed) AS (
    SELECT 'identity-flags', (
        SELECT count(*) = 2
        FROM pg_catalog.pg_roles r
        WHERE r.oid IN (resolver, definer) AND r.rolcanlogin = (r.oid = resolver)
          AND NOT (r.rolsuper OR r.rolbypassrls OR r.rolinherit OR r.rolcreatedb OR r.rolcreaterole OR r.rolreplication)
    ) FROM allowed
    UNION ALL
    SELECT 'no-membership-path', NOT EXISTS (
        -- Сначала явные рёбра, включая ADMIN; дополнительно эффективные MEMBER/USAGE/SET ко всем ролям каталога.
        SELECT FROM pg_catalog.pg_auth_members WHERE member IN (resolver, definer)
    ) AND NOT EXISTS (
        SELECT FROM pg_catalog.pg_roles r
        CROSS JOIN (VALUES (resolver), (definer)) AS runtime(oid)
        WHERE r.oid <> runtime.oid AND (pg_catalog.pg_has_role(runtime.oid,r.oid,'MEMBER')
            OR pg_catalog.pg_has_role(runtime.oid,r.oid,'USAGE')
            OR pg_catalog.pg_has_role(runtime.oid,r.oid,'SET'))
    ) AND NOT pg_catalog.pg_has_role(api,resolver,'SET')
      AND NOT pg_catalog.pg_has_role(api,definer,'SET') FROM allowed
    UNION ALL
    SELECT 'database-connect-only', pg_catalog.has_database_privilege(resolver,'migo_stand','CONNECT')
        AND NOT pg_catalog.has_database_privilege(resolver,'migo_stand','CREATE,TEMPORARY,CONNECT WITH GRANT OPTION')
        AND NOT pg_catalog.has_database_privilege(resolver,'postgres','CONNECT')
        AND NOT pg_catalog.has_database_privilege(resolver,'template1','CONNECT')
        AND NOT pg_catalog.has_database_privilege(definer,'migo_stand','CONNECT') FROM allowed
    UNION ALL
    SELECT 'narrow-schema-only', pg_catalog.has_schema_privilege(resolver,'migo_resolver_gate','USAGE')
        AND NOT pg_catalog.has_schema_privilege(resolver,'migo_resolver_gate','CREATE,USAGE WITH GRANT OPTION')
        AND NOT pg_catalog.has_schema_privilege(resolver,'migo_resolver_private','USAGE,CREATE')
        AND NOT pg_catalog.has_type_privilege(resolver,'migo_resolver_private.route_kind','USAGE')
        AND NOT pg_catalog.has_schema_privilege(resolver,'migo_resolver_club_probe','USAGE,CREATE')
        AND NOT pg_catalog.has_schema_privilege(resolver,'public','USAGE,CREATE')
        AND NOT pg_catalog.has_schema_privilege(resolver,'migo_meta','USAGE,CREATE')
        AND NOT pg_catalog.has_schema_privilege(definer,'migo_resolver_club_probe','USAGE,CREATE')
        AND NOT pg_catalog.has_schema_privilege(api,'migo_resolver_gate','USAGE,CREATE')
        AND NOT pg_catalog.has_schema_privilege(api,'migo_resolver_private','USAGE,CREATE') FROM allowed
    UNION ALL
    SELECT 'no-grants-on-fixture-tables', NOT EXISTS (
        SELECT FROM pg_catalog.pg_class c JOIN pg_catalog.pg_namespace n ON n.oid=c.relnamespace
        WHERE n.nspname IN ('migo_resolver_gate','migo_resolver_private','migo_resolver_club_probe') AND c.relkind='r'
          AND (pg_catalog.has_table_privilege(resolver,c.oid,'SELECT,INSERT,UPDATE,DELETE,TRUNCATE,TRIGGER,REFERENCES,MAINTAIN')
             OR pg_catalog.has_any_column_privilege(resolver,c.oid,'SELECT,INSERT,UPDATE,REFERENCES')
             OR (n.nspname='migo_resolver_club_probe'
                 AND pg_catalog.has_table_privilege(definer,c.oid,'SELECT,INSERT,UPDATE,DELETE,TRUNCATE,TRIGGER,REFERENCES,MAINTAIN')))
    ) AND NOT pg_catalog.has_table_privilege(api,'migo_resolver_private.route_key',
                                           'SELECT,INSERT,UPDATE,DELETE,TRUNCATE,TRIGGER,REFERENCES,MAINTAIN')
      AND NOT pg_catalog.has_any_column_privilege(api,'migo_resolver_private.route_key','SELECT,INSERT,UPDATE,REFERENCES')
      AND (SELECT count(*)=2 FROM migo_resolver_club_probe.marker) FROM allowed
    UNION ALL
    SELECT 'one-function-no-grant-option', (
        SELECT count(*)=1 AND bool_and(p.oid=allowed.entrypoint)
        FROM pg_catalog.pg_proc p JOIN pg_catalog.pg_namespace n ON n.oid=p.pronamespace
        WHERE n.nspname IN ('migo_resolver_gate','migo_resolver_private','migo_resolver_club_probe')
          AND pg_catalog.has_function_privilege(resolver,p.oid,'EXECUTE')
    ) AND NOT pg_catalog.has_function_privilege(resolver,entrypoint,'EXECUTE WITH GRANT OPTION')
      AND NOT pg_catalog.has_function_privilege(api,entrypoint,'EXECUTE') FROM allowed
    UNION ALL
    SELECT 'locked-definer', EXISTS (
        SELECT FROM pg_catalog.pg_proc p WHERE p.oid=allowed.entrypoint AND p.proowner=definer
          AND p.prosecdef AND p.proisstrict AND p.provolatile='s' AND p.prorettype='uuid'::regtype
          AND p.proconfig=ARRAY['search_path=pg_catalog, migo_resolver_private, pg_temp']
    ) AND (SELECT count(*)=2 FROM pg_catalog.pg_namespace n
           WHERE n.nspname IN ('migo_resolver_gate','migo_resolver_private') AND n.nspowner=definer)
      AND (SELECT c.relowner=definer FROM pg_catalog.pg_class c
           WHERE c.oid='migo_resolver_private.route_key'::regclass) FROM allowed
    UNION ALL
    SELECT 'public-and-default-closed', NOT EXISTS (
        SELECT FROM pg_catalog.pg_database d
        CROSS JOIN LATERAL pg_catalog.aclexplode(coalesce(d.datacl,pg_catalog.acldefault('d',d.datdba))) grant_row
        WHERE d.datname='migo_stand' AND grant_row.grantee=0
    ) AND NOT EXISTS (
        SELECT FROM pg_catalog.pg_namespace n
        CROSS JOIN LATERAL pg_catalog.aclexplode(coalesce(n.nspacl,pg_catalog.acldefault('n',n.nspowner))) grant_row
        WHERE n.nspname IN ('public','migo_resolver_gate','migo_resolver_private','migo_resolver_club_probe') AND grant_row.grantee=0
    ) AND NOT EXISTS (
        SELECT FROM pg_catalog.pg_class c JOIN pg_catalog.pg_namespace n ON n.oid=c.relnamespace
        CROSS JOIN LATERAL pg_catalog.aclexplode(coalesce(c.relacl,pg_catalog.acldefault('r',c.relowner))) grant_row
        WHERE n.nspname IN ('migo_resolver_gate','migo_resolver_private','migo_resolver_club_probe')
          AND c.relkind='r' AND grant_row.grantee=0
    ) AND NOT EXISTS (
        SELECT FROM pg_catalog.pg_proc p JOIN pg_catalog.pg_namespace n ON n.oid=p.pronamespace
        CROSS JOIN LATERAL pg_catalog.aclexplode(coalesce(p.proacl,pg_catalog.acldefault('f',p.proowner))) grant_row
        WHERE n.nspname IN ('migo_resolver_gate','migo_resolver_private','migo_resolver_club_probe') AND grant_row.grantee=0
    ) AND EXISTS (
        SELECT FROM pg_catalog.pg_default_acl d WHERE d.defaclrole=definer AND d.defaclobjtype='f' AND d.defaclnamespace=0
          AND NOT EXISTS (SELECT FROM pg_catalog.aclexplode(d.defaclacl) grant_row WHERE grant_row.grantee=0)
    ) FROM allowed
    UNION ALL
    SELECT 'future-type-default-closed', EXISTS (
        SELECT FROM pg_catalog.pg_default_acl d WHERE d.defaclrole=definer AND d.defaclobjtype='T' AND d.defaclnamespace=0
          AND NOT EXISTS (SELECT FROM pg_catalog.aclexplode(d.defaclacl) grant_row WHERE grant_row.grantee=0)
    ) AND EXISTS (
        SELECT FROM pg_catalog.pg_type t WHERE t.oid='migo_resolver_gate.default_type_probe'::regtype
          AND t.typowner=definer AND t.typtype='e'
          AND NOT EXISTS (
              SELECT FROM pg_catalog.aclexplode(coalesce(t.typacl,pg_catalog.acldefault('T',t.typowner))) grant_row
              WHERE grant_row.grantee=0
          )
    ) AND NOT pg_catalog.has_type_privilege(resolver,'migo_resolver_gate.default_type_probe','USAGE')
      AND NOT pg_catalog.has_type_privilege(api,'migo_resolver_gate.default_type_probe','USAGE') FROM allowed
)
SELECT label || '=' || CASE WHEN passed THEN 'ok' ELSE 'deny' END FROM checks ORDER BY label;
