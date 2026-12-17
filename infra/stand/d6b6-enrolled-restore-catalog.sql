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
)
SELECT jsonb_build_object(
    'owner',(SELECT pg_get_userbyid(datdba) FROM db),
    'schemas',(SELECT jsonb_object_agg(nspname,pg_get_userbyid(nspowner)) FROM ns),
    'extensions',(SELECT jsonb_agg(jsonb_build_array(e.extname,e.extversion,n.nspname) ORDER BY e.extname)
                  FROM pg_extension e JOIN pg_namespace n ON n.oid=e.extnamespace),
    'publicAccess',EXISTS (SELECT FROM privileges WHERE grantee='PUBLIC' AND kind IN
       ('database','schema','relation','column','routine')),
    'acl',(SELECT jsonb_agg(to_jsonb(p) ORDER BY kind,label,grantor,grantee,privilege_type,is_grantable) FROM privileges p),
    'defaults',(SELECT jsonb_agg(jsonb_build_array(schema_name,pg_get_userbyid(defaclrole),defaclobjtype)
                                ORDER BY schema_name,pg_get_userbyid(defaclrole),defaclobjtype) FROM defaults),
    'relations',(SELECT jsonb_object_agg(label,jsonb_build_array(relkind,pg_get_userbyid(relowner),relrowsecurity,
                       relforcerowsecurity,reloptions)) FROM rel),
    'columns',(SELECT jsonb_agg(jsonb_build_array(r.label,a.attnum,a.attname,format_type(a.atttypid,a.atttypmod),
                       a.attnotnull,a.attgenerated,a.attidentity,pg_get_expr(d.adbin,d.adrelid,false))
                       ORDER BY r.label,a.attnum)
               FROM rel r JOIN pg_attribute a ON a.attrelid=r.oid
               LEFT JOIN pg_attrdef d ON d.adrelid=a.attrelid AND d.adnum=a.attnum
               WHERE a.attnum>0 AND NOT a.attisdropped),
    'routines',(SELECT jsonb_object_agg(label,jsonb_build_array(pg_get_userbyid(proowner),prosecdef,
                        proconfig,pg_get_functiondef(oid),prosrc)) FROM routines),
    'policies',(SELECT jsonb_agg(jsonb_build_array(r.label,p.polname,p.polcmd,p.polpermissive,
                       ARRAY(SELECT CASE WHEN role_id=0 THEN 'PUBLIC' ELSE pg_get_userbyid(role_id) END
                             FROM unnest(p.polroles) role_id ORDER BY 1),
                       pg_get_expr(p.polqual,p.polrelid,false),pg_get_expr(p.polwithcheck,p.polrelid,false)) ORDER BY r.label,p.polname)
                FROM pg_policy p JOIN rel r ON p.polrelid=r.oid),
    'constraints',(SELECT jsonb_agg(jsonb_build_array(r.label,c.conname,c.convalidated,c.condeferrable,c.condeferred,
                         c.conenforced,pg_get_constraintdef(c.oid,false)) ORDER BY r.label,c.conname)
                   FROM pg_constraint c JOIN rel r ON r.oid=c.conrelid),
    'indexes',(SELECT jsonb_agg(jsonb_build_array(r.label,c.relname,i.indisvalid,i.indisready,pg_get_indexdef(c.oid))
                         ORDER BY r.label,c.relname) FROM pg_index i JOIN rel r ON r.oid=i.indrelid
                         JOIN pg_class c ON c.oid=i.indexrelid),
    'triggers',(SELECT jsonb_agg(jsonb_build_array(r.label,t.tgname,t.tgtype,t.tgenabled,t.tgdeferrable,t.tginitdeferred,
                      pg_get_triggerdef(t.oid,false)) ORDER BY r.label,t.tgname)
                FROM pg_trigger t JOIN rel r ON r.oid=t.tgrelid WHERE NOT t.tgisinternal));
