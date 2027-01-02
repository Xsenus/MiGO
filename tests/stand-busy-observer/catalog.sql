-- Fixed synthetic placements. The same coach serves both sites of A.
DO $$
DECLARE
    a constant uuid := '10000000-0000-0000-0000-000000000001';
    b constant uuid := '10000000-0000-0000-0000-000000000002';
    v1 constant uuid := '20000000-0000-0000-0000-000000000001';
    v2 constant uuid := '20000000-0000-0000-0000-000000000002';
    c1 constant uuid := '30000000-0000-0000-0000-000000000001';
    c2 constant uuid := '30000000-0000-0000-0000-000000000002';
    coach constant uuid := '30000000-0000-0000-0000-000000000003';
    t uuid;
BEGIN
    FOREACH t IN ARRAY ARRAY[a,b] LOOP
        INSERT INTO migo_catalog.tenant(id) VALUES (t);
        INSERT INTO migo_catalog.venue(tenant_id,id,timezone_name)
            VALUES (t,v1,CASE WHEN t=a THEN 'Europe/Berlin' ELSE 'UTC' END);
        INSERT INTO migo_catalog.resource(tenant_id,id,kind,court_venue_id)
            VALUES (t,c1,'court',v1),(t,coach,'coach',NULL);
        INSERT INTO migo_catalog.resource_venue(tenant_id,venue_id,resource_id,kind)
            VALUES (t,v1,c1,'court'),(t,v1,coach,'coach');
    END LOOP;
    INSERT INTO migo_catalog.venue(tenant_id,id,timezone_name) VALUES (a,v2,'Asia/Novosibirsk');
    INSERT INTO migo_catalog.resource(tenant_id,id,kind,court_venue_id) VALUES (a,c2,'court',v2);
    INSERT INTO migo_catalog.resource_venue(tenant_id,venue_id,resource_id,kind)
        VALUES (a,v2,c2,'court'),(a,v2,coach,'coach');
END;
$$;
