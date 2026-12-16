-- Снимок эффективных (в том числе PUBLIC) прав fixture-ролей, без значения user data/secret.
WITH actors AS (SELECT oid, rolname FROM pg_roles WHERE rolname IN (__ACTORS__)),
schemas AS (
    SELECT oid, nspname FROM pg_namespace
    WHERE nspname NOT IN ('pg_catalog','information_schema','pg_toast')
      AND nspname !~ '^pg_(toast_)?temp_[0-9]+$'
),
relations AS (
    SELECT c.*, n.nspname || '.' || c.relname AS name FROM pg_class c JOIN schemas n ON n.oid=c.relnamespace
),
functions AS (
    SELECT p.*, n.nspname || '.' || p.proname || '(' || oidvectortypes(p.proargtypes) || ')' AS name
    FROM pg_proc p JOIN schemas n ON n.oid=p.pronamespace
),
effective AS (
    SELECT a.rolname::text AS actor, 'database' AS kind, current_database()::text AS object, v.priv
    FROM actors a CROSS JOIN (VALUES ('CONNECT'),('CREATE'),('TEMPORARY')) v(priv)
    WHERE has_database_privilege(a.oid,current_database(),v.priv)
    UNION ALL
    SELECT a.rolname,'schema',n.nspname,v.priv FROM actors a CROSS JOIN schemas n
    CROSS JOIN (VALUES ('USAGE'),('CREATE')) v(priv) WHERE has_schema_privilege(a.oid,n.oid,v.priv)
    UNION ALL
    SELECT a.rolname,'relation',c.name,v.priv FROM actors a CROSS JOIN relations c
    CROSS JOIN (VALUES ('SELECT'),('INSERT'),('UPDATE'),('DELETE'),('TRUNCATE'),('REFERENCES'),('TRIGGER'),('MAINTAIN')) v(priv)
    WHERE c.relkind IN ('r','p','v','m','f') AND has_table_privilege(a.oid,c.oid,v.priv)
    UNION ALL
    SELECT a.rolname,'column',c.name || '.' || col.attname,v.priv
    FROM actors a CROSS JOIN relations c JOIN pg_attribute col ON col.attrelid=c.oid
    CROSS JOIN (VALUES ('SELECT'),('INSERT'),('UPDATE'),('REFERENCES')) v(priv)
    WHERE c.relkind IN ('r','p','v','m','f') AND col.attnum>0 AND NOT col.attisdropped
      AND has_column_privilege(a.oid,c.oid,col.attnum,v.priv) AND NOT has_table_privilege(a.oid,c.oid,v.priv)
    UNION ALL
    SELECT a.rolname,'function',p.name,'EXECUTE' FROM actors a CROSS JOIN functions p
    WHERE has_function_privilege(a.oid,p.oid,'EXECUTE')
    UNION ALL
    SELECT a.rolname,'sequence',c.name,v.priv FROM actors a CROSS JOIN relations c
    CROSS JOIN (VALUES ('USAGE'),('SELECT'),('UPDATE')) v(priv)
    WHERE c.relkind='S' AND has_sequence_privilege(a.oid,c.oid,v.priv)
)
SELECT jsonb_build_object(
    'effective', COALESCE((SELECT jsonb_agg(jsonb_build_array(actor, kind, object, priv) ORDER BY actor,kind,object,priv) FROM effective),'[]'::jsonb),
    'publicOrDelegation', EXISTS (
        -- PUBLIC не имеет ни одного прикладного права. Никто из stand actors не получает GRANT OPTION.
        SELECT FROM (
            SELECT COALESCE(datacl,acldefault('d',datdba)) AS acl FROM pg_database WHERE datname=current_database()
            UNION ALL SELECT nspacl FROM pg_namespace WHERE oid IN (SELECT oid FROM schemas)
            UNION ALL SELECT relacl FROM relations
            UNION ALL SELECT a.attacl FROM pg_attribute a JOIN relations c ON c.oid=a.attrelid WHERE a.attnum>0
            UNION ALL SELECT COALESCE(proacl,acldefault('f',proowner)) FROM functions
            UNION ALL SELECT COALESCE(typacl,acldefault('T',typowner))
                FROM pg_type WHERE typnamespace IN (SELECT oid FROM schemas) AND typtype='e'
        ) x CROSS JOIN LATERAL aclexplode(x.acl) grant_row
        WHERE grant_row.grantee=0 OR (grant_row.is_grantable AND grant_row.grantee IN (SELECT oid FROM actors))
    )
);
