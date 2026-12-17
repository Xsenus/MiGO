-- Стабильные имена и определения, не OID системного каталога, с одинаковым search_path.
-- ACL нормализованы до точных grantor/grantee/permission/grantability tuples.
WITH ns AS (
    SELECT * FROM pg_namespace
    WHERE nspname NOT IN ('pg_catalog','information_schema','pg_toast')
      AND nspname !~ '^pg_(toast_)?temp_[0-9]+$'
), rel AS (
    SELECT c.*, n.nspname||'.'||c.relname AS label FROM pg_class c JOIN ns n ON n.oid=c.relnamespace
    WHERE c.relkind IN ('r','p','m','v','f','S')
), routines AS (
    SELECT p.*, n.nspname||'.'||p.proname||'('||replace(oidvectortypes(p.proargtypes),' ','')||')' AS label
    FROM pg_proc p JOIN ns n ON n.oid=p.pronamespace
), defaults AS (
    SELECT d.*, coalesce(n.nspname,'GLOBAL') AS schema_name
    FROM pg_default_acl d LEFT JOIN pg_namespace n ON n.oid=d.defaclnamespace
), db AS (
    SELECT * FROM pg_database WHERE datname=current_database()
), collations AS (
    SELECT c.oid,jsonb_build_array(n.nspname,c.collname,c.collprovider,c.collisdeterministic,c.collencoding,
                                 c.collcollate,c.collctype,c.colllocale,c.collicurules,c.collversion) AS props
    FROM pg_collation c JOIN pg_namespace n ON n.oid=c.collnamespace
), acl_sets(kind,label,entries) AS (
    SELECT 'database',datname,coalesce(datacl,acldefault('d',datdba)) FROM db
    UNION ALL SELECT 'schema',nspname,coalesce(nspacl,acldefault('n',nspowner)) FROM ns
    UNION ALL SELECT 'relation',label,coalesce(relacl,acldefault(CASE WHEN relkind='S' THEN 's' ELSE 'r' END::"char",relowner)) FROM rel
    UNION ALL SELECT 'column',r.label||'.'||a.attname,a.attacl FROM rel r JOIN pg_attribute a ON a.attrelid=r.oid
        WHERE a.attnum<>0 AND NOT a.attisdropped
    UNION ALL SELECT 'routine',label,coalesce(proacl,acldefault('f',proowner)) FROM routines
    UNION ALL SELECT 'type',n.nspname||'.'||t.typname,coalesce(t.typacl,acldefault('T',t.typowner))
        FROM pg_type t JOIN ns n ON n.oid=t.typnamespace WHERE t.typisdefined AND t.typrelid=0 AND t.typelem=0
    UNION ALL SELECT 'default',schema_name||':'||pg_get_userbyid(defaclrole)||':'||defaclobjtype::text,defaclacl FROM defaults
), privileges AS (
    SELECT s.kind,s.label,pg_get_userbyid(a.grantor) AS grantor,
           CASE WHEN a.grantee=0 THEN 'PUBLIC' ELSE pg_get_userbyid(a.grantee) END AS grantee,
           a.privilege_type,a.is_grantable
    FROM acl_sets s CROSS JOIN LATERAL aclexplode(s.entries) a
), foreign_edges AS (
    SELECT c.*,child.label AS child_table,parent.label AS parent_table
    FROM pg_constraint c JOIN rel child ON child.oid=c.conrelid JOIN rel parent ON parent.oid=c.confrelid
    WHERE c.contype='f'
), action_names(code,label) AS (VALUES ('a','noaction'),('r','restrict'),('c','cascade'),('n','setnull'),('d','setdefault')),
actual_ri AS (
    SELECT f.oid,t.tgrelid,t.tgtype::int,ns.nspname::text,p.proname::text,t.tgenabled::text,
           t.tgdeferrable,t.tginitdeferred,t.tgnargs::int
    FROM foreign_edges f JOIN pg_trigger t ON t.tgconstraint=f.oid AND t.tgisinternal
    JOIN pg_proc p ON p.oid=t.tgfoid JOIN pg_namespace ns ON ns.oid=p.pronamespace
), expected_ri AS (
    -- Обычный FK без секционирования: child INSERT/UPDATE и parent DELETE/UPDATE. NO ACTION наследует
    -- отсрочку FK, а RESTRICT/CASCADE/SET NULL/SET DEFAULT выполняются сразу. O — обычный origin.
    SELECT f.oid,r.target,r.event,'pg_catalog'::text AS schema_name,r.func,'O'::text AS enabled,
           r.can_defer AND f.condeferrable,r.can_defer AND f.condeferred,0 AS args
    FROM foreign_edges f JOIN action_names d ON d.code=f.confdeltype::text
    JOIN action_names u ON u.code=f.confupdtype::text
    CROSS JOIN LATERAL (VALUES
        (f.conrelid,5,'RI_FKey_check_ins',true),(f.conrelid,17,'RI_FKey_check_upd',true),
        (f.confrelid,9,'RI_FKey_'||d.label||'_del',d.code='a'),
        (f.confrelid,17,'RI_FKey_'||u.label||'_upd',u.code='a')) r(target,event,func,can_defer)
), bad_ri AS (
    (SELECT * FROM actual_ri EXCEPT ALL SELECT * FROM expected_ri)
    UNION ALL
    (SELECT * FROM expected_ri EXCEPT ALL SELECT * FROM actual_ri)
)
SELECT jsonb_build_object(
    'owner',(SELECT pg_get_userbyid(datdba) FROM db),
    'databaseLocale',(SELECT jsonb_build_array(pg_encoding_to_char(encoding),datlocprovider,datcollate,datctype,
                                  datlocale,daticurules,datcollversion) FROM db),
    'schemas',(SELECT jsonb_object_agg(nspname,pg_get_userbyid(nspowner)) FROM ns),
    'extensions',(SELECT jsonb_agg(jsonb_build_array(e.extname,e.extversion,n.nspname) ORDER BY e.extname)
                  FROM pg_extension e JOIN pg_namespace n ON n.oid=e.extnamespace),
    'publicAccess',EXISTS (SELECT FROM privileges WHERE grantee='PUBLIC' AND kind IN
       ('database','schema','relation','column','routine')),
    'nativeRiActive', NOT EXISTS (SELECT FROM bad_ri)
        AND NOT EXISTS (SELECT FROM foreign_edges WHERE NOT conenforced OR NOT convalidated),
    'nativeRi',(SELECT jsonb_agg(jsonb_build_array(f.child_table,f.parent_table,f.conname,r.label,t.tgtype,
                    t.nspname,t.proname,t.tgenabled,t.tgdeferrable,t.tginitdeferred,t.tgnargs)
                    ORDER BY f.child_table,f.parent_table,f.conname,r.label,t.tgtype,t.proname)
                FROM actual_ri t JOIN foreign_edges f ON f.oid=t.oid JOIN rel r ON r.oid=t.tgrelid),
    'acl',(SELECT jsonb_agg(to_jsonb(p) ORDER BY kind,label,grantor,grantee,privilege_type,is_grantable) FROM privileges p),
    'defaults',(SELECT jsonb_agg(jsonb_build_array(schema_name,pg_get_userbyid(defaclrole),defaclobjtype)
                                ORDER BY schema_name,pg_get_userbyid(defaclrole),defaclobjtype) FROM defaults),
    'relations',(SELECT jsonb_object_agg(label,jsonb_build_array(relkind,pg_get_userbyid(relowner),relrowsecurity,
                       relforcerowsecurity,reloptions)) FROM rel),
    'columns',(SELECT jsonb_agg(jsonb_build_array(r.label,a.attnum,a.attname,format_type(a.atttypid,a.atttypmod),
                       a.attnotnull,a.attgenerated,a.attidentity,pg_get_expr(d.adbin,d.adrelid,false),co.props)
                       ORDER BY r.label,a.attnum)
               FROM rel r JOIN pg_attribute a ON a.attrelid=r.oid
               LEFT JOIN pg_attrdef d ON d.adrelid=a.attrelid AND d.adnum=a.attnum
               LEFT JOIN collations co ON co.oid=a.attcollation
               WHERE a.attnum>0 AND NOT a.attisdropped),
    'routines',(SELECT jsonb_object_agg(label,jsonb_build_array(pg_get_userbyid(proowner),prosecdef,
                        proconfig,pg_get_functiondef(oid),prosrc)) FROM routines),
    -- pg_dump разбирает выражение заново: PostgreSQL разворачивает вложенные AND от row comparison.
    -- Встроенный deparser с pretty=true опускает только лишние скобки, не операторы и не нужную группировку.
    'policies',(SELECT jsonb_agg(jsonb_build_array(r.label,p.polname,p.polcmd,p.polpermissive,
                       ARRAY(SELECT CASE WHEN role_id=0 THEN 'PUBLIC' ELSE pg_get_userbyid(role_id) END
                             FROM unnest(p.polroles) role_id ORDER BY 1),
                       pg_get_expr(p.polqual,p.polrelid,true),pg_get_expr(p.polwithcheck,p.polrelid,true)) ORDER BY r.label,p.polname)
                FROM pg_policy p JOIN rel r ON p.polrelid=r.oid),
    'constraints',(SELECT jsonb_agg(jsonb_build_array(r.label,c.conname,c.convalidated,c.condeferrable,c.condeferred,
                         c.conenforced,pg_get_constraintdef(c.oid,false)) ORDER BY r.label,c.conname)
                   FROM pg_constraint c JOIN rel r ON r.oid=c.conrelid),
    'indexes',(SELECT jsonb_agg(jsonb_build_array(r.label,c.relname,i.indisvalid,i.indisready,pg_get_indexdef(c.oid),
                         (SELECT jsonb_agg(co.props ORDER BY x.ordinal)
                          FROM unnest(i.indcollation) WITH ORDINALITY x(collation_id,ordinal)
                          LEFT JOIN collations co ON co.oid=x.collation_id))
                         ORDER BY r.label,c.relname) FROM pg_index i JOIN rel r ON r.oid=i.indrelid
                         JOIN pg_class c ON c.oid=i.indexrelid),
    'triggers',(SELECT jsonb_agg(jsonb_build_array(r.label,t.tgname,t.tgtype,t.tgenabled,t.tgdeferrable,t.tginitdeferred,
                      pg_get_triggerdef(t.oid,false)) ORDER BY r.label,t.tgname)
                FROM pg_trigger t JOIN rel r ON r.oid=t.tgrelid WHERE NOT t.tgisinternal));
