-- Only loaded by the third disposable HTTP test. Never part of an interactive club.
-- A1 has 250 bookings, then 249 historical seats on the following local day.
-- A2 and B reuse the active booking's UUID. Counting either neighbor would break the limit.
DO $$
DECLARE
    site record;
    anchor date := (now() AT TIME ZONE 'Asia/Novosibirsk')::date + 2;
    booked timestamptz := (anchor + time '11:00') AT TIME ZONE 'Asia/Novosibirsk';
    game_slot timestamptz := (anchor + 1 + time '12:00') AT TIME ZONE 'Asia/Novosibirsk';
    shared uuid := gen_random_uuid();
BEGIN
    IF EXISTS (SELECT FROM club.entry) THEN RAISE EXCEPTION 'Expected an empty club'; END IF;
    FOR site IN SELECT tenant,venue FROM club.access WHERE actor='player' LOOP
        PERFORM set_config('club.tenant',site.tenant::text,true),set_config('club.venue',site.venue::text,true),
                set_config('club.actor','player',true);
        INSERT INTO club.entry(tenant,venue,id,customer,court,coach,starts,ends,price,status,payment,version,provider)
        SELECT site.tenant,site.venue,CASE WHEN n=1 THEN shared ELSE gen_random_uuid() END,
            'player',1,false,booked,booked+interval '1 hour',120000,
            CASE WHEN n=1 THEN 'confirmed' ELSE 'cancelled' END,
            CASE WHEN n=1 THEN 'paid' ELSE 'unpaid' END,2,CASE WHEN n=1 THEN 'local' END
        FROM generate_series(1,CASE WHEN (site.tenant,site.venue)=(1,1) THEN 250 ELSE 1 END) n;
        INSERT INTO club.receipt(tenant,venue,entry_id,actor,request_id,fingerprint,action,version,snapshot)
        SELECT tenant,venue,id,'player',gen_random_uuid(),decode(repeat('00',32),'hex'),
            CASE WHEN v=1 THEN 'book' WHEN id=shared THEN 'pay' ELSE 'cancel' END,v,
            CASE WHEN v=1 THEN to_jsonb(e)||jsonb_build_object(
                'version',1,'status','confirmed','payment','unpaid','provider',null) ELSE to_jsonb(e) END
        FROM club.entry e CROSS JOIN generate_series(1,2) v
        WHERE (e.tenant,e.venue)=(site.tenant,site.venue);
    END LOOP;

    -- Rejoining a free game keeps the old seat numbers. There is only one active seat per game.
    PERFORM set_config('club.tenant','1',true),set_config('club.venue','1',true);
    INSERT INTO club.entry(tenant,venue,id,customer,court,coach,starts,ends,price,status,payment,version)
    SELECT 1,1,gen_random_uuid(),'openplay',c,false,game_slot,game_slot+interval '1 hour',0,'confirmed','unpaid',1
    FROM generate_series(1,3) c;
    INSERT INTO club.game(tenant,venue,id,starts,court,coach,revision,roster)
    SELECT 1,1,id,starts,court,false,166,
        jsonb_build_object('Starts',starts,'Phase','open','Terms',jsonb_build_object(
            'Minimum',1,'Capacity',2,'Fee',0,'CutoffMinutes',60,
            'Seats',jsonb_build_object('Order','fifo','Minutes',10,'Rejoin',true)),
            'Seats',jsonb_agg(jsonb_build_object('Actor','player','Id',gen_random_uuid(),
                     'Amount',0,'State',CASE WHEN n=83 THEN 'confirmed' ELSE 'cancelled' END) ORDER BY n))
    FROM club.entry CROSS JOIN generate_series(1,83) n
    WHERE customer='openplay' GROUP BY id,starts,court;

    INSERT INTO club.play_log(tenant,venue,actor,request_id,fingerprint,game_id,revision,action,seat_id,amount,released)
    SELECT 1,1,CASE WHEN v=1 THEN 'admin' ELSE 'player' END,gen_random_uuid(),decode(repeat('00',32),'hex'),id,v,
        CASE WHEN v=1 THEN 'create' WHEN v%2=0 THEN 'join' ELSE 'leave' END,
        CASE WHEN v%2=0 THEN (roster->'Seats'->(v/2-1)->>'Id')::uuid END,
        CASE WHEN v%2=0 THEN 0 END,
        CASE WHEN v>1 AND v%2=1 THEN ARRAY[(roster->'Seats'->(v/2-1)->>'Id')::uuid] ELSE '{}'::uuid[] END
    FROM club.game CROSS JOIN generate_series(1,166) v;
END $$;
