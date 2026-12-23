-- Private LocalClub only. Keep complete versions for historical quotes and retry detection.
CREATE TABLE club.tariff_log (
    tenant int NOT NULL, venue int NOT NULL, revision int NOT NULL CHECK (revision>0),
    actor text NOT NULL CHECK (actor IN ('owner','admin')),
    request_id uuid NOT NULL, fingerprint bytea NOT NULL CHECK(octet_length(fingerprint)=32),
    recorded_at timestamptz NOT NULL DEFAULT clock_timestamp(),
    action text NOT NULL CHECK(action IN ('policy','add','stop','reprice')),
    rule_id uuid, admin_edit boolean NOT NULL, same_day boolean NOT NULL,
    rules jsonb NOT NULL CHECK(jsonb_typeof(rules)='array' AND jsonb_array_length(rules)<=32),
    PRIMARY KEY (tenant,venue,revision),
    UNIQUE (tenant,venue,actor,request_id),
    CHECK ((action='policy')=(rule_id IS NULL)),
    FOREIGN KEY(tenant,venue,actor) REFERENCES club.access(tenant,venue,actor)
);
INSERT INTO club.tariff_log(tenant,venue,revision,actor,request_id,fingerprint,action,admin_edit,same_day,rules)
SELECT tenant,venue,1,actor,gen_random_uuid(),decode(repeat('00',32),'hex'),'policy',false,false,'[]'
FROM club.access WHERE actor='owner';
ALTER TABLE club.receipt ADD COLUMN tariff_revision int,
    ADD FOREIGN KEY (tenant,venue,tariff_revision) REFERENCES club.tariff_log(tenant,venue,revision);
ALTER TABLE club.tariff_log ENABLE ROW LEVEL SECURITY;
ALTER TABLE club.tariff_log FORCE ROW LEVEL SECURITY;

CREATE POLICY tariff_history ON club.tariff_log FOR SELECT TO club_runtime
    USING (club.allowed(tenant,venue) AND club.actor() IN ('owner','admin'));
GRANT SELECT, INSERT ON club.tariff_log TO club_runtime;
CREATE POLICY tariff_quotes ON club.tariff_log FOR SELECT TO club_projection
    USING (club.allowed(tenant,venue) AND club.actor() IN ('owner','admin','player','guest','coach'));
GRANT SELECT(tenant,venue,revision,rules,admin_edit,same_day) ON club.tariff_log TO club_projection;

-- The invitation board and customer calendar need prices, never audit data or management access.
CREATE FUNCTION club.tariff_sheet(t int,v int) RETURNS TABLE(rev int,items jsonb)
LANGUAGE sql STABLE SECURITY DEFINER SET search_path = pg_catalog, club AS $$
    SELECT revision,rules FROM club.tariff_log WHERE tenant=t AND venue=v ORDER BY revision DESC LIMIT 1
$$;
ALTER FUNCTION club.tariff_sheet(int,int) OWNER TO club_projection;
GRANT EXECUTE ON FUNCTION club.tariff_sheet(int,int) TO club_runtime,club_play;

-- Staff cannot grant themselves authority or switch the effective-date policy.
CREATE FUNCTION club.tariff_permitted(t int,v int,n int,op text,delegated boolean,immediate boolean)
RETURNS boolean LANGUAGE sql STABLE SECURITY DEFINER SET search_path = pg_catalog, club AS $$
    SELECT n=revision+1 AND (club.actor()='owner' OR
        (club.actor()='admin' AND op IN ('add','stop','reprice') AND admin_edit AND delegated AND same_day=immediate))
    FROM club.tariff_log WHERE tenant=t AND venue=v ORDER BY revision DESC LIMIT 1
$$;
ALTER FUNCTION club.tariff_permitted(int,int,int,text,boolean,boolean) OWNER TO club_projection;
GRANT EXECUTE ON FUNCTION club.tariff_permitted(int,int,int,text,boolean,boolean) TO club_runtime;
CREATE POLICY tariff_change ON club.tariff_log FOR INSERT TO club_runtime
    WITH CHECK (club.allowed(tenant,venue) AND actor=club.actor()
        AND club.tariff_permitted(tenant,venue,revision,action,admin_edit,same_day));
