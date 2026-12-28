using System.Security.Cryptography;
using System.Text.Json;
using MiGO.Api.Modules.LocalClub;
using Npgsql;

internal static class CoachPayProof
{
    // Test-only yesterday, with no change to the server clock. Require the exact disposable
    // fixture left by check_coach_pay, never a saved installation or an arbitrary lesson.
    internal static async Task PastLessons(NpgsqlConnection c)
    {
        await using var q = new NpgsqlCommand("""
            DO $$
            DECLARE
                yesterday date := (clock_timestamp() AT TIME ZONE 'Asia/Novosibirsk')::date-1;
                slot timestamptz;
                lesson uuid;
                person int;
            BEGIN
                IF EXISTS (SELECT FROM club.installation) OR (SELECT count(*) FROM club.coach_policy)<>3
                    OR (SELECT count(*) FROM club.coach_accrual)<>3
                    OR NOT EXISTS (SELECT FROM club.coach_accrual WHERE tenant=1 AND venue=1 AND sequence=3
                        AND reason='void' AND amount=0 AND rule_revision=2)
                    THEN RAISE EXCEPTION 'Unexpected training club'; END IF;
                PERFORM set_config('club.tenant','1',true),set_config('club.venue','1',true);
                INSERT INTO club.coach_policy(tenant,venue,revision,actor,staff_id,author,request_id,fingerprint,effective,terms)
                SELECT tenant,venue,4,actor,staff_id,author,gen_random_uuid(),fingerprint,yesterday,
                    jsonb_build_object('Lesson',terms->'Lesson','Trigger','paid_attended','NoShow',
                        jsonb_build_object('Kind','fixed','Value',3700))
                FROM club.coach_policy WHERE revision=1;
                slot := (yesterday+time '10:00') AT TIME ZONE 'Asia/Novosibirsk';
                FOREACH person IN ARRAY ARRAY[5,6,6] LOOP
                    PERFORM set_config('club.actor','guest',true);
                    lesson := gen_random_uuid();
                    INSERT INTO club.entry(tenant,venue,id,customer,court,coach,coach_id,starts,ends,price,status,payment,version)
                    VALUES(1,1,lesson,'guest',person-4,true,person,slot,slot+interval '1 hour',200000,'confirmed','unpaid',1);
                    INSERT INTO club.receipt(tenant,venue,actor,request_id,fingerprint,action,entry_id,version,snapshot,tariff_revision)
                    SELECT tenant,venue,customer,gen_random_uuid(),decode(repeat('00',32),'hex'),'book',id,1,to_jsonb(e),1
                    FROM club.entry e WHERE id=lesson;
                    UPDATE club.entry SET version=2,payment='paid',provider='local' WHERE id=lesson;
                    INSERT INTO club.receipt(tenant,venue,actor,request_id,fingerprint,action,entry_id,version,snapshot)
                    SELECT tenant,venue,customer,gen_random_uuid(),decode(repeat('00',32),'hex'),'pay',id,2,to_jsonb(e)
                    FROM club.entry e WHERE id=lesson;
                    IF person=5 THEN
                        PERFORM set_config('club.actor','admin',true);
                        UPDATE club.entry SET version=3,status='attended' WHERE id=lesson;
                        INSERT INTO club.receipt(tenant,venue,actor,staff_id,request_id,fingerprint,action,entry_id,version,snapshot)
                        SELECT tenant,venue,'admin',3,gen_random_uuid(),decode(repeat('00',32),'hex'),'attend',id,3,to_jsonb(e)
                        FROM club.entry e WHERE id=lesson;
                    ELSE
                        slot := slot+interval '1 hour';
                    END IF;
                END LOOP;
            END $$;
            """,c);
        await q.ExecuteNonQueryAsync();
    }

    // On the third disposable past lesson, apply the real attendance transition one
    // tick before the end. Hold its entry, slot and receipt until the owner waits.
    // No HTTP clock override or change to the running database clock.
    internal static async Task HoldAttendance(NpgsqlConnection c)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        var ct = limit.Token;
        await using var tx = await c.BeginTransactionAsync(ct);
        await new NpgsqlCommand("""
            SET LOCAL club.tenant='1'; SET LOCAL club.venue='1';
            SET LOCAL club.actor='admin'; SET LOCAL club.staff_id='3'
            """,c).ExecuteNonQueryAsync(ct);
        ClubEntry old;
        await using (var read = new NpgsqlCommand("""
            SELECT id,number,starts FROM club.entry
            WHERE tenant=1 AND venue=1 AND customer='guest' AND coach AND coach_id=6 AND court=2
                AND starts AT TIME ZONE 'Asia/Novosibirsk' =
                    (clock_timestamp() AT TIME ZONE 'Asia/Novosibirsk')::date-1+time '11:00'
                AND price=200000 AND status='confirmed' AND payment='paid' AND version=2
                AND NOT EXISTS (SELECT FROM club.installation)
                AND (SELECT count(*) FROM club.coach_accrual)=5 FOR UPDATE
            """,c))
        await using (var rows=await read.ExecuteReaderAsync(ct))
        {
            if (!await rows.ReadAsync(ct)) throw new InvalidOperationException("Missing race fixture");
            old = new(rows.GetGuid(0),rows.GetInt64(1),"guest",new(rows.GetDateTime(2)),2,true,200000,
                "confirmed","paid",2,6);
        }
        var cmd = new ClubCommand(Guid.NewGuid(),"attend",old.Id,old.Version,null,null,null,null,null,null);
        await ClubStore.LockResources(c,old,cmd,ct);
        var next = ClubRules.Apply(cmd,"admin",old,old.Starts.AddHours(1).AddTicks(-1));
        await ClubStore.SaveEntry(c,cmd,old,next,null,null,SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(cmd)),ct);
        Console.WriteLine("attendance pending");
        await using var observe = new NpgsqlCommand("""
            SELECT EXISTS (SELECT FROM pg_locks l WHERE l.locktype='advisory'
                AND NOT l.granted AND pg_backend_pid()=ANY(pg_blocking_pids(l.pid)))
            """,c);
        while (await observe.ExecuteScalarAsync(ct) is not true)
            await Task.Delay(10,ct);
        await tx.CommitAsync(ct);
        Console.WriteLine("posting blocked");
    }

    internal static async Task Run(NpgsqlConnection c, Guid session, Guid view, CancellationToken ct)
    {
        await using var tx = await c.BeginTransactionAsync(ct);
        async Task<object?> Scalar(string sql)
        {
            await using var q = new NpgsqlCommand(sql,c);
            return await q.ExecuteScalarAsync(ct);
        }

        // Reuse the same IDs in all three sites. Keep setup and all test data inside the rollback.
        await new NpgsqlCommand("""
            DO $$
            DECLARE site record;
            BEGIN
                FOR site IN SELECT * FROM (VALUES (1,1),(1,2),(2,1)) v(t,b) LOOP
                    PERFORM set_config('club.tenant',site.t::text,true),set_config('club.venue',site.b::text,true),
                        set_config('club.actor','player',true);
                    INSERT INTO club.staff_assignment(tenant,venue,actor,staff_id,display_name)
                    VALUES(site.t,site.b,'coach',5,'Coach A');
                    INSERT INTO club.coach_calendar(tenant,venue,staff_id) VALUES(site.t,site.b,5);
                    INSERT INTO club.entry(tenant,venue,id,customer,court,coach,coach_id,starts,ends,price,status,payment,version)
                    VALUES(site.t,site.b,'00000000-0000-0000-0000-000000000022','player',1,true,5,
                        '2001-01-02 03:00Z','2001-01-02 04:00Z',200000,'confirmed','unpaid',1);
                    INSERT INTO club.receipt(tenant,venue,actor,request_id,fingerprint,action,entry_id,version,snapshot,tariff_revision)
                    SELECT tenant,venue,customer,gen_random_uuid(),decode(repeat('00',32),'hex'),'book',id,1,to_jsonb(e),1
                    FROM club.entry e WHERE tenant=site.t AND venue=site.b AND id='00000000-0000-0000-0000-000000000022';
                    INSERT INTO club.coach_policy(tenant,venue,revision,actor,staff_id,author,request_id,fingerprint,effective,terms)
                    VALUES(site.t,site.b,1,'owner',11,'fixture',gen_random_uuid(),decode(repeat('00',32),'hex'),
                        '2001-01-01','{"Lesson":{"Kind":"fixed","Value":1000}}');
                    INSERT INTO club.coach_accrual(tenant,venue,entry_id,sequence,actor,staff_id,author,request_id,
                        fingerprint,entry_version,quote_version,rule_revision,fee,amount,reason)
                    VALUES(site.t,site.b,'00000000-0000-0000-0000-000000000022',1,'owner',11,'fixture',gen_random_uuid(),
                        decode(repeat('00',32),'hex'),1,1,1,80000,1000*site.t+site.b,'lesson');
                END LOOP;
            END $$;
            SET LOCAL ROLE club_runtime;
            SET LOCAL club.tenant='1'; SET LOCAL club.venue='1'; SET LOCAL club.actor='owner';
            """,c).ExecuteNonQueryAsync(ct);
        await using (var bind = new NpgsqlCommand("SELECT set_config('club.tariff_session',$1,true)",c))
        {
            bind.Parameters.AddWithValue(session.ToString("D"));
            await bind.ExecuteNonQueryAsync(ct);
        }
        const string empty = """
            SELECT NOT EXISTS (SELECT FROM club.coach_policy) AND NOT EXISTS (SELECT FROM club.coach_accrual)
                AND NOT EXISTS (SELECT FROM club.coach_lessons(1,1,'2001-01-02 00:00Z'))
            """;
        if (await Scalar(empty) is not true) throw new InvalidOperationException("Unconfirmed staff read");
        await using (var login = new NpgsqlCommand("SELECT club.admit_staff($1)",c))
        {
            login.Parameters.AddWithValue(view);
            if (await login.ExecuteScalarAsync(ct) is not true) throw new InvalidOperationException("Owner fixture");
        }
        if (await Scalar("""
            SELECT (SELECT count(*) FROM club.coach_policy)=1
                AND (SELECT array_agg(amount) FROM club.coach_accrual)=ARRAY[1001]::bigint[]
                AND (SELECT count(*) FROM club.coach_lessons(1,1,'2001-01-02 00:00Z') WHERE consistent)=1
                AND NOT EXISTS (SELECT FROM club.coach_lessons(1,2,'2001-01-02 00:00Z'))
                AND NOT EXISTS (SELECT FROM club.coach_lessons(2,1,'2001-01-02 00:00Z'))
                AND NOT EXISTS (SELECT FROM club.receipt) AND NOT EXISTS (SELECT FROM club.entry)
            """) is not true) throw new InvalidOperationException("Coach pay crossed venue or exposed raw data");
        foreach (var sql in new[] {
            "DELETE FROM club.coach_policy", "UPDATE club.coach_accrual SET amount=0",
            "DELETE FROM club.coach_accrual", "UPDATE club.coach_policy SET terms=NULL",
            """
            INSERT INTO club.coach_policy(tenant,venue,revision,request_id,fingerprint,effective)
            VALUES(2,1,2,gen_random_uuid(),decode(repeat('00',32),'hex'),'2001-01-01')
            """,
            """
            INSERT INTO club.coach_accrual(tenant,venue,entry_id,sequence,request_id,fingerprint,entry_version,
                quote_version,rule_revision,fee,amount,reason)
            VALUES(1,2,'00000000-0000-0000-0000-000000000022',2,gen_random_uuid(),decode(repeat('00',32),'hex'),
                1,1,1,80000,0,'void')
            """ })
        {
            await tx.SaveAsync("attempt",ct);
            try
            {
                await Scalar(sql);
                throw new InvalidOperationException("Unexpected coach pay write");
            }
            catch (PostgresException e) when (e.SqlState==PostgresErrorCodes.InsufficientPrivilege)
            {
                await tx.RollbackAsync("attempt",ct);
            }
        }
        await Scalar("SET LOCAL club.actor='admin'");
        if (await Scalar(empty) is not true) throw new InvalidOperationException("Wrong role read");
        await tx.RollbackAsync(ct);
        Console.WriteLine("Coach pay isolation: same IDs, two clubs, branch, owner only, no raw records or mutations OK.");
    }
}
