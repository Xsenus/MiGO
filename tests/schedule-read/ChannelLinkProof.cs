using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using MiGO.Api.Modules.Access;
using Npgsql;

namespace MiGO.Schedule.ReadProbe;

internal static class ChannelLinkProof
{
    private sealed class Input
    {
        public required int Port { get; init; }
        public required string Data { get; init; }
        public required string Setup { get; init; }
        public required string Writer { get; init; }
        public required string Consent { get; init; }
        public required string First { get; init; }
        public required string Second { get; init; }
        public required string Other { get; init; }
        public required long Seconds { get; init; }
        public required bool Resume { get; init; }
    }

    private static Guid Id(int n) => new(n,0,0,new byte[8]);
    private static void Require(bool ok, string step)
    {
        if (!ok) throw new InvalidOperationException("Failed channel proof: " + step);
    }

    internal static async Task<int> RunAsync()
    {
        if (!Console.IsInputRedirected || Console.ReadLine() is not { } line) return 2;
        var input = JsonSerializer.Deserialize<Input>(line)!;
        var root = Directory.GetParent(input.Data)!;
        if (root.Parent?.FullName != Path.TrimEndingDirectorySeparator(Path.GetFullPath(Path.GetTempPath())) ||
            !root.Name.StartsWith("migo-channel-",StringComparison.Ordinal) ||
            Path.GetFileName(input.Data) != "data" || !File.Exists(Path.Combine(input.Data,"postmaster.pid")) ||
            new[] {input.Setup,input.Writer,input.Consent,input.First,input.Second,input.Other}.Any(k => k.Length != 64 || !k.All(char.IsAsciiHexDigit)))
            return 2;
        var settings = new NpgsqlConnectionStringBuilder
        {
            Host=OperatingSystem.IsWindows() ? "127.0.0.1" : root.FullName, Port=input.Port, Database="postgres", Username="channel_setup", Password=input.Setup,
            SslMode=SslMode.Disable, Pooling=false, Timeout=4, CommandTimeout=8
        };
        await using var control = new NpgsqlConnection(settings.ConnectionString);
        await control.OpenAsync();
        await using (var marker = new NpgsqlCommand("SHOW data_directory",control))
            Require(control.PostgreSqlVersion.Major == 18 && await marker.ExecuteScalarAsync() is string actual &&
                Path.GetFullPath(actual)==Path.GetFullPath(input.Data),"private PG18 directory");
        if (!input.Resume) await Install(control,input);
        settings.Username = "channel_writer";
        settings.Password = input.Writer;
        settings.Pooling = true;
        settings.MaxPoolSize = 4;
        await using var writer = NpgsqlDataSource.Create(settings.ConnectionString);
        settings.Username = "channel_consent";
        settings.Password = input.Consent;
        await using var issuer = NpgsqlDataSource.Create(settings.ConnectionString);
        await Exercise(control,writer,issuer,input);
        return 0;
    }

    private static async Task Run(NpgsqlConnection c,string sql)
    {
        await using var q = new NpgsqlCommand(sql,c);
        await q.ExecuteNonQueryAsync();
    }

    private static string Part(string file,string first,string? end=null)
    {
        var text = File.ReadAllText(file);
        int start = text.IndexOf(first,StringComparison.Ordinal);
        return text[start..(end is null ? text.Length : text.IndexOf(end,start,StringComparison.Ordinal))];
    }

    private static async Task Install(NpgsqlConnection c, Input input)
    {
        // Load just the original table/function definitions into an empty test cluster.
        // No migration history, shared database, login, catalog or existing grant is modified.
        await using var tx = await c.BeginTransactionAsync();
        await Run(c,"""
            CREATE ROLE migo_owner NOLOGIN;
            CREATE ROLE migo_session_probe_reader NOLOGIN NOINHERIT;
            CREATE ROLE channel_writer NOLOGIN NOSUPERUSER NOINHERIT NOBYPASSRLS;
            CREATE ROLE channel_consent NOLOGIN NOSUPERUSER NOINHERIT NOBYPASSRLS;
            CREATE SCHEMA migo_catalog;
            REVOKE ALL ON SCHEMA public,migo_catalog FROM PUBLIC;
            CREATE TABLE migo_catalog.tenant(id uuid PRIMARY KEY);
            CREATE TABLE migo_catalog.venue(tenant_id uuid REFERENCES migo_catalog.tenant, id uuid, PRIMARY KEY(tenant_id,id));
            CREATE FUNCTION migo_catalog.tenant_scope() RETURNS uuid LANGUAGE sql STABLE
                AS $$ SELECT nullif(current_setting('migo.tenant_id',true),'')::uuid $$;
            """);
        await Run(c,Part("src/migrations/SessionStoreBaseline.sql","CREATE SCHEMA migo_session_store;"));
        await Run(c,Part("infra/stand/c1-persistent-read.sql","CREATE SCHEMA migo_c1_read;","CREATE TABLE migo_c1_read.booking"));
        await Run(c,Part("infra/stand/c2-persistent-write.sql","CREATE SCHEMA migo_c2_gate;","CREATE FUNCTION migo_c2_control."));
        await Run(c,Part("infra/stand/d2-joined-session.sql","CREATE SCHEMA migo_d2_scope;","CREATE POLICY d2_subject"));
        await Run(c,"""
            ALTER TABLE migo_c1_read.tenant_state ENABLE ROW LEVEL SECURITY;
            ALTER TABLE migo_c1_read.tenant_state FORCE ROW LEVEL SECURITY;
            ALTER TABLE migo_c1_read.venue_grant ENABLE ROW LEVEL SECURITY;
            ALTER TABLE migo_c1_read.venue_grant FORCE ROW LEVEL SECURITY;
            CREATE POLICY tenant_read ON migo_c1_read.tenant_state FOR SELECT TO channel_writer,channel_consent
                USING (tenant_id=migo_catalog.tenant_scope());
            CREATE POLICY grant_read ON migo_c1_read.venue_grant FOR SELECT TO channel_writer,channel_consent
                USING (tenant_id=migo_catalog.tenant_scope() AND account_id=migo_session_store.scope_uuid('migo.session_subject_id'));
            CREATE POLICY session_read ON migo_session_store.verified_session FOR SELECT TO channel_writer,channel_consent
                USING (tenant_id=migo_catalog.tenant_scope() AND account_id=migo_session_store.scope_uuid('migo.session_subject_id'));
            CREATE POLICY member_read ON migo_session_store.membership_admission FOR SELECT TO channel_writer,channel_consent
                USING (tenant_id=migo_catalog.tenant_scope() AND account_id=migo_session_store.scope_uuid('migo.session_subject_id'));
            CREATE POLICY venue_read ON migo_d2_scope.venue_admission FOR SELECT TO channel_writer,channel_consent
                USING (tenant_id=migo_catalog.tenant_scope() AND account_id=migo_session_store.scope_uuid('migo.session_subject_id'));
            GRANT USAGE ON SCHEMA migo_catalog,migo_c1_read,migo_c2_gate,migo_session_store,migo_d2_scope TO channel_writer,channel_consent;
            GRANT EXECUTE ON FUNCTION migo_c2_gate.lock_current_tenant(),migo_catalog.tenant_scope(),
                migo_session_store.scope_uuid(text) TO channel_writer,channel_consent;
            GRANT SELECT ON migo_session_store.membership_admission,migo_session_store.verified_session,
                migo_d2_scope.venue_admission,migo_c1_read.tenant_state TO channel_writer,channel_consent;
            GRANT SELECT(tenant_id,account_id,venue_id,active,revision) ON migo_c1_read.venue_grant TO channel_writer,channel_consent;
            """);
        await Run(c,File.ReadAllText("infra/stand/channel-links.sql"));
        await using (var q = new NpgsqlCommand("SELECT set_config('probe.pw',$1,true),set_config('probe.consent',$2,true)",c))
        {
            q.Parameters.AddWithValue(input.Writer);
            q.Parameters.AddWithValue(input.Consent);
            await q.ExecuteNonQueryAsync();
        }
        await Run(c,"""
            DO $$ BEGIN
                EXECUTE format('ALTER ROLE channel_writer LOGIN PASSWORD %L',current_setting('probe.pw'));
                EXECUTE format('ALTER ROLE channel_consent LOGIN PASSWORD %L',current_setting('probe.consent'));
            END $$;
            """);
        await Seed(c);
        await tx.CommitAsync();
    }
    private static async Task Seed(NpgsqlConnection c)
    {
        foreach (int tenant in new[]{1,2})
        {
            await Run(c,$"""
                INSERT INTO migo_catalog.tenant VALUES('{Id(tenant)}');
                INSERT INTO migo_catalog.venue VALUES('{Id(tenant)}','{Id(41)}');
                INSERT INTO migo_c1_read.tenant_state VALUES('{Id(tenant)}',true);
                INSERT INTO migo_c1_read.venue_calendar_projection VALUES('{Id(tenant)}','{Id(41)}');
                """);
        }
        await Run(c,$"""
            INSERT INTO migo_catalog.venue VALUES('{Id(1)}','{Id(42)}');
            INSERT INTO migo_c1_read.venue_calendar_projection VALUES('{Id(1)}','{Id(42)}');
            """);
        foreach (var (tenant,account,session,admission) in new[]{(1,11,21,31),(2,11,22,31),(1,12,23,33),(2,12,25,33)})
        {
            await Run(c,$"""
                INSERT INTO migo_c1_read.membership VALUES('{Id(tenant)}','{Id(account)}',true);
                INSERT INTO migo_c1_read.venue_grant VALUES('{Id(tenant)}','{Id(account)}','{Id(41)}',true);
                INSERT INTO migo_session_store.membership_admission
                    VALUES('{Id(tenant)}','{Id(account)}','{Id(admission)}',now()-interval '10 minutes');
                INSERT INTO migo_session_store.verified_session
                    VALUES('{Id(tenant)}','{Id(session)}','{Id(account)}','{Id(admission)}',
                           now()-interval '9 minutes',now()+interval '10 minutes');
                INSERT INTO migo_d2_scope.venue_admission
                    VALUES('{Id(tenant)}','{Id(account)}','{Id(admission)}','{Id(41)}');
                """);
        }
        await Run(c,$"""
            INSERT INTO migo_c1_read.venue_grant VALUES('{Id(1)}','{Id(11)}','{Id(42)}',true);
            INSERT INTO migo_d2_scope.venue_admission VALUES('{Id(1)}','{Id(11)}','{Id(31)}','{Id(42)}');
            INSERT INTO migo_session_store.verified_session
                VALUES('{Id(1)}','{Id(24)}','{Id(11)}','{Id(31)}',now()-interval '8 minutes',now()+interval '10 minutes');
            INSERT INTO migo_channel.installation VALUES
                ('{Id(1)}','Telegram','{Id(51)}'),('{Id(1)}','Max','{Id(51)}'),('{Id(2)}','Max','{Id(52)}');
            """);
        foreach (var (intent,tenant,account,session,admission,provider,installation) in new[]{
            (101,1,11,21,31,"Telegram",51),(102,1,11,21,31,"Max",51),(103,2,11,22,31,"Max",52),
            (104,1,12,23,33,"Telegram",51),(105,1,12,23,33,"Max",51),(106,1,12,23,33,"Max",51)})
        {
            var end = intent == 105 ? "now()-interval '1 second'" : "now()+interval '5 minutes'";
            await Run(c,$"""
                INSERT INTO migo_channel.intent VALUES('{Id(tenant)}','{Id(account)}','{Id(admission)}',
                    '{Id(session)}','{Id(41)}','{Id(intent)}','{provider}','{Id(installation)}','{Id(61)}',
                    now()-interval '5 minutes',{end});
                """);
        }
    }

    private static string Launch(string key,Guid intent,long seconds,bool secondSubject=false)
    {
        var date = seconds.ToString(System.Globalization.CultureInfo.InvariantCulture);
        var start = intent.ToString("N");
        string user = secondSubject ? """{"id":12346}""" : """{"id":12345}""";
        string text = $"auth_date={date}\nstart_param={start}\nuser={user}";
        var secret = HMACSHA256.HashData("WebAppData"u8,Convert.FromHexString(key));
        var tag = Convert.ToHexStringLower(HMACSHA256.HashData(secret,Encoding.UTF8.GetBytes(text)));
        return $"start_param={start}&auth_date={date}&hash={tag}&user={Uri.EscapeDataString(user)}";
    }

    private static async Task Exercise(NpgsqlConnection control,NpgsqlDataSource writer,NpgsqlDataSource issuer,Input input)
    {
        const StandIdentityProvider tg = StandIdentityProvider.Telegram, max = StandIdentityProvider.Max;
        StandChannelInstallation Registration(StandIdentityProvider provider,int number,int tenant,string key) =>
            new(provider,Id(number),Id(tenant),TimeSpan.FromMinutes(3),Convert.FromHexString(key),
                new Dictionary<long,Guid>{{12345,Id(61)},{12346,Id(62)}});
        var routes = new StandChannelVerifier([
            Registration(tg,51,1,input.First), Registration(max,51,1,input.Second), Registration(max,52,2,input.Other)]);
        var store = new PostgresChannelLinks(writer,routes);
        var consent = new PostgresChannelConsent(issuer,routes,TimeSpan.FromMinutes(3));
        StandSessionSelection a = new(Id(21),new(Id(1),Id(11))), b = new(Id(22),new(Id(2),Id(11))),
            peer = new(Id(23),new(Id(1),Id(12))), other = new(Id(24),a.Scope);
        Task<bool> Send(StandSessionSelection s,int intent,StandIdentityProvider provider,string key,int route=51,
            int venue=41,long? seconds=null) => store.ConfirmAsync(s,Id(venue),Id(intent),provider,Id(route),
                Launch(key,Id(intent),seconds ?? input.Seconds),CancellationToken.None);
        Task<bool> Has(StandSessionSelection s,StandIdentityProvider provider,int route=51,int venue=41) =>
            store.HasConfirmedAsync(s,Id(venue),new(provider,Id(route),Id(61)),CancellationToken.None);
        async Task Counts(int claims,int links)
        {
            await using var q = new NpgsqlCommand("""
                SELECT (SELECT count(*) FROM migo_channel.consumed)=$1 AND
                    (SELECT count(*) FROM migo_channel.binding)=$2
                """,control);
            q.Parameters.AddWithValue(claims);
            q.Parameters.AddWithValue(links);
            Require(await q.ExecuteScalarAsync() is true,"wrong totals");
        }

        if (input.Resume)
        {
            var saved = await ExerciseConsent(control,issuer,consent,store,input,a,b,peer,other);
            // Read after restart without relying on the client's confirmation response.
            // Consent has its own fixture and may have won the race on the first run.
            await Counts(6+saved,5+saved);
            Require(await Has(a,tg) && await Has(other,max) && await Has(b,max,52)
                && !await Has(peer,max) && !await Has(b,max) && !await Has(a,max,52),"durable D2 links");
            await Counts(6+saved,5+saved);
            Require(!await Send(a,101,tg,input.First) && !await Send(peer,104,tg,input.First),"replay after restart");
            await Counts(6+saved,5+saved);
            await Run(control,$"UPDATE migo_session_store.verified_session SET revoked_at=now() WHERE session_id='{Id(21)}'");
            Require(!await Has(a,tg) && await Has(other,tg),"independent devices");
            await Run(control,$"UPDATE migo_session_store.membership_admission SET revoked_at=now() WHERE tenant_id='{Id(1)}' AND account_id='{Id(11)}'");
            Require(!await Has(other,tg) && await Has(b,max,52),"fresh admission check");
            Console.WriteLine("PG18 restart: durable claims, duplicate, session and membership revocation OK.");
            return;
        }

        await Counts(0,0);
        Require(!await Has(a,tg) && !await Send(b,101,tg,input.First) && !await Send(other,101,tg,input.First)
            && !await Send(peer,101,tg,input.First) && !await Send(a,101,tg,input.First,venue:42)
            && !await Send(a,101,max,input.Second) && !await Send(a,101,tg,input.Other)
            && !await Send(peer,105,max,input.Second),"scope or expired intent");
        Require(!await Send(a,101,tg,input.First,seconds:input.Seconds-200)
            && !await Send(a,101,tg,input.First,seconds:input.Seconds+600),"database clock");
        await Run(control,$"UPDATE migo_c1_read.tenant_state SET enabled=false WHERE tenant_id='{Id(1)}'");
        Require(!await Send(a,101,tg,input.First),"disabled tenant");
        await Run(control,$"UPDATE migo_c1_read.tenant_state SET enabled=true WHERE tenant_id='{Id(1)}'");
        await Counts(0,0);
        // Force a late database error after the claim. Retrying must still be possible.
        await Run(control,"""
            CREATE FUNCTION refuse_link() RETURNS trigger LANGUAGE plpgsql AS $$
            BEGIN RAISE check_violation USING MESSAGE='synthetic rollback'; END $$;
            CREATE CONSTRAINT TRIGGER refuse_link AFTER INSERT ON migo_channel.binding
                DEFERRABLE INITIALLY DEFERRED FOR EACH ROW EXECUTE FUNCTION refuse_link();
            """);
        Require(!await Send(a,101,tg,input.First),"late error");
        await Counts(0,0);
        await Run(control,"DROP TRIGGER refuse_link ON migo_channel.binding; DROP FUNCTION refuse_link()");
        var results = await Task.WhenAll(Enumerable.Range(0,8).Select(_ => Send(a,101,tg,input.First)));
        Require(results.Count(ok => ok)==1,"concurrent confirmation");
        Require(await Has(a,tg) && await Has(other,tg) && !await Has(peer,tg) && !await Has(b,tg)
            && await Has(a,tg,venue:42) && !await Has(a,max),"isolation");
        // A current grant is needed separately on the second venue.
        await Run(control,$"UPDATE migo_c1_read.venue_grant SET active=false,revision=revision+1 WHERE venue_id='{Id(42)}'");
        Require(!await Has(a,tg,venue:42) && await Has(a,tg),"sibling venue grant");
        var disabled = new PostgresChannelLinks(writer,new([]));
        Require(!await disabled.HasConfirmedAsync(a,Id(41),new(tg,Id(51),Id(61)),CancellationToken.None),"removed route");
        Require(!await Send(peer,104,tg,input.First) && !await Send(peer,104,tg,input.First),"conflict");
        await Counts(2,1);
        await RevokeDuringWait(control, () => Send(peer,106,max,input.Second));
        await Counts(2,1);
        await Run(control,$"UPDATE migo_c1_read.venue_grant SET active=true,revision=revision+1 WHERE tenant_id='{Id(1)}' AND account_id='{Id(12)}'");
        // Discard the second reply after a normal commit, then recover by reading
        // through a new process. This does not simulate an uncertain database commit.
        Require(await Send(a,102,max,input.Second),"independent MAX link");
        _ = await Send(b,103,max,input.Other,52);
        Require(!await Has(a,max,52) && !await Has(b,max) && !await Has(peer,max),"separate clubs");
        await Counts(4,3);
        var result = await ExerciseConsent(control,issuer,consent,store,input,a,b,peer,other);
        await SessionCap(control,issuer,routes,consent,a,other);
        await Counts(5+result,4+result);
        await using var raw = writer.CreateCommand("""
            SELECT NOT EXISTS(SELECT FROM migo_channel.intent) AND NOT EXISTS(SELECT FROM migo_channel.binding)
                AND NOT has_table_privilege('migo_channel.intent','INSERT')
                AND NOT has_table_privilege('migo_channel.binding','UPDATE,DELETE,TRUNCATE')
                AND NOT (SELECT rolsuper OR rolbypassrls FROM pg_roles WHERE rolname=current_user)
            """);
        Require(await raw.ExecuteScalarAsync() is true,"unbound connection or role");
        Console.WriteLine("PG18 D2: two clubs, both channels, wrong intent, clock, 8 confirmations, conflict and queued revoke OK.");
    }

    private static async Task SessionCap(NpgsqlConnection control,NpgsqlDataSource issuer,StandChannelVerifier routes,
        PostgresChannelConsent consent,StandSessionSelection owner,StandSessionSelection other)
    {
        var wide = new PostgresChannelConsent(issuer,routes,TimeSpan.FromHours(1));
        var subject = new StandExternalIdentity(StandIdentityProvider.Telegram,Id(51),Id(62));
        var request = Id(205);
        var token = CancellationToken.None;
        var capped = await wide.BeginAsync(owner,Id(41),request,subject,token)
            ?? throw new InvalidOperationException("capped intent missing");

        async Task<(DateTime Start,DateTime End)> Window()
        {
            await using var q = new NpgsqlCommand("""
                SELECT i.starts_at,i.expires_at FROM migo_channel.intent i
                JOIN migo_session_store.verified_session s USING(tenant_id,session_id,account_id,admission_id)
                WHERE i.tenant_id=$1 AND i.account_id=$2 AND i.request_id=$3 AND i.intent_id=$4
                    AND i.session_id=$5 AND i.expires_at=s.expires_at AND i.starts_at<i.expires_at
                    AND i.expires_at<i.starts_at+interval '1 hour'
                """,control);
            q.Parameters.AddWithValue(owner.Scope.TenantId);
            q.Parameters.AddWithValue(owner.Scope.AccountId);
            q.Parameters.AddWithValue(request);
            q.Parameters.AddWithValue(capped);
            q.Parameters.AddWithValue(owner.SessionId);
            await using var row = await q.ExecuteReaderAsync();
            Require(await row.ReadAsync(),"session cap missing");
            return (row.GetDateTime(0),row.GetDateTime(1));
        }

        var original = await Window();
        Require(await wide.BeginAsync(owner,Id(41),request,subject,token)==capped && await Window()==original &&
            await consent.BeginAsync(owner,Id(41),request,subject,token)==capped && await Window()==original,
            "session cap and immutable retry window");
        Require(await wide.BeginAsync(other,Id(41),request,subject,token) is null &&
            await wide.WithdrawAsync(owner,Id(41),capped,token) &&
            await wide.BeginAsync(owner,Id(41),request,subject,token) is null && await Window()==original,
            "closed request cannot revive");
        Console.WriteLine("D2 consent: session cap, unchanged start and expiry on both retries, withdrawal OK.");
    }

    private static async Task<int> ExerciseConsent(NpgsqlConnection control,NpgsqlDataSource issuer,
        PostgresChannelConsent consent,PostgresChannelLinks store,Input input,
        StandSessionSelection a,StandSessionSelection b,StandSessionSelection peer,StandSessionSelection other)
    {
        const StandIdentityProvider tg = StandIdentityProvider.Telegram, max = StandIdentityProvider.Max;
        var token = CancellationToken.None;
        var telegram = new StandExternalIdentity(tg,Id(51),Id(62));
        var second = new StandExternalIdentity(max,Id(51),Id(62));
        Task<Guid?> Begin(StandSessionSelection who,int key,StandExternalIdentity subject,int site=41) =>
            consent.BeginAsync(who,Id(site),Id(key),subject,token);
        Task<bool> Cancel(StandSessionSelection who,Guid id,int site=41) =>
            consent.WithdrawAsync(who,Id(site),id,token);
        async Task<Guid> Find(int request)
        {
            await using var q = new NpgsqlCommand("SELECT intent_id FROM migo_channel.intent WHERE request_id=$1",control);
            q.Parameters.AddWithValue(Id(request));
            return (Guid)(await q.ExecuteScalarAsync())!;
        }
        async Task<long> SignedSecond()
        {
            // The protocols report whole seconds. A launch before the intent (even by
            // a fraction of a second) must be refused, so wait on the actual database time.
            using var until = new CancellationTokenSource(TimeSpan.FromSeconds(3));
            await using var q = new NpgsqlCommand("""
                SELECT floor(extract(epoch FROM clock_timestamp()))::bigint
                FROM migo_channel.intent
                HAVING max(starts_at)<=date_trunc('second',clock_timestamp())
                """,control);
            while (true)
            {
                if (await q.ExecuteScalarAsync(until.Token) is long now) return now;
                await Task.Delay(20,until.Token);
            }
        }
        Task<bool> Confirm(StandSessionSelection who,Guid intent,long seconds,bool viaMax=false) =>
            store.ConfirmAsync(who,Id(41),intent,viaMax ? max : tg,Id(51),
                Launch(viaMax ? input.Second : input.First,intent,seconds,true),token);

        var contender = new StandSessionSelection(Id(25),new(Id(2),Id(12)));
        var destination = new StandExternalIdentity(max,Id(52),Id(62));
        async Task<bool> IsBound() => await store.HasConfirmedAsync(contender,Id(41),destination,token);
        Task<bool> Complete(Guid request,long signed) => store.ConfirmAsync(contender,Id(41),request,max,
            Id(52),Launch(input.Other,request,signed,true),token);

        async Task<int> Race(Guid request,long signed)
        {
            await using var tx = await control.BeginTransactionAsync();
            await Run(control,$"SET LOCAL migo.tenant_id='{Id(2)}'; SELECT migo_c2_gate.lock_current_tenant()");
            var confirm = Complete(request,signed);
            var withdraw = Cancel(contender,request);
            // PostgreSQL may place the second waiter behind either the holder or the first waiter.
            await using var waiting = new NpgsqlCommand("""
                SELECT count(DISTINCT usename)=2 FROM pg_stat_activity
                WHERE usename IN ('channel_consent','channel_writer') AND cardinality(pg_blocking_pids(pid))>0
                """,control);
            using var until = new CancellationTokenSource(TimeSpan.FromSeconds(2));
            while (await waiting.ExecuteScalarAsync(until.Token) is not true)
                await Task.Delay(10,until.Token);
            await tx.CommitAsync();
            var results = await Task.WhenAll(confirm,withdraw);
            Require(results[0]!=results[1] && await IsBound()==results[0] &&
                await Cancel(contender,request)==results[1] && !await Complete(request,signed) &&
                await Begin(contender,204,destination) is null,"contradictory terminal states");
            Console.WriteLine("D2 consent: both requests observed waiting, one terminal outcome OK.");
            return results[0] ? 1 : 0;
        }

        await using var rights = issuer.CreateCommand("""
            SELECT NOT has_table_privilege('migo_channel.binding','SELECT,INSERT,UPDATE,DELETE')
                AND NOT has_table_privilege('migo_channel.consumed','INSERT,UPDATE,DELETE')
                AND NOT has_table_privilege('migo_channel.intent','UPDATE,DELETE,TRUNCATE')
                AND NOT EXISTS(SELECT FROM migo_channel.intent)
            """);
        Require(await rights.ExecuteScalarAsync() is true,"consent separation");
        if (input.Resume)
        {
            var withdrawn = await Find(201);
            var linked = await Find(202);
            var pending = await Find(203);
            var now = await SignedSecond();
            Require(await Begin(a,201,telegram) is null && !await Confirm(a,withdrawn,now)
                && await Cancel(a,withdrawn),"withdrawal after restart");
            Require(await Begin(peer,202,telegram) is null && !await Cancel(peer,linked)
                && await store.HasConfirmedAsync(peer,Id(41),telegram,token),"cannot withdraw a completed link");
            Require(await Begin(peer,203,second)==pending && await Confirm(peer,pending,now,true)
                && !await Confirm(peer,pending,now,true) && !await Cancel(peer,pending)
                && await store.HasConfirmedAsync(peer,Id(41),second,token),"recover pending request");
            var contested = await Find(204);
            bool won = await IsBound();
            Require(await Cancel(contender,contested)!=won && !await Complete(contested,now)
                && await Begin(contender,204,destination) is null,"race after restart");
            Console.WriteLine("D2 consent: withdrawn, completed, contested and pending requests survived restart OK.");
            return won ? 1 : 0;
        }
        Require(await Begin(b,201,telegram) is null && await Begin(a,201,telegram with { SubjectId=Id(999) }) is null
            && await Begin(a,201,telegram,42) is null,"wrong club, subject or suspended venue");
        var issued = await Task.WhenAll(Enumerable.Range(0,8).Select(_ => Begin(a,201,telegram)));
        Guid first = issued[0] ?? throw new InvalidOperationException("intent missing");
        Require(first != Guid.Empty && first != Id(201) && issued.All(x => x==first),"idempotent issuance");
        Require(await Begin(other,201,telegram) is null && await Begin(a,201,second) is null &&
            !await Cancel(other,first) && !await Cancel(peer,first) && !await Cancel(b,first)
            && !await Cancel(a,first,42),"cross-device or changed intent");
        Require(await Cancel(a,first) && await Cancel(a,first) && await Begin(a,201,telegram) is null,
            "withdrawal retry");
        Guid actual = await Begin(peer,202,telegram) ?? throw new InvalidOperationException("pending link missing");
        Guid pendingId = await Begin(peer,203,second) ?? throw new InvalidOperationException("second channel missing");
        Require(first!=actual && pendingId!=actual && !await Confirm(peer,actual,input.Seconds),"launch before intent");
        var challenge = await Begin(contender,204,destination) ?? throw new InvalidOperationException("race intent missing");
        var signed = await SignedSecond();
        Require(!await Confirm(a,first,signed) && await Confirm(peer,actual,signed)
            && !await Cancel(peer,actual) && await store.HasConfirmedAsync(peer,Id(41),telegram,token)
            && !await store.HasConfirmedAsync(a,Id(41),telegram,token),"consent/confirmation order");
        Console.WriteLine("D2 consent: 8 retries, same session only, explicit withdrawal, signed approval and isolation OK.");
        return await Race(challenge,signed);
    }

    private static async Task RevokeDuringWait(NpgsqlConnection control,Func<Task<bool>> send)
    {
        await using var tx = await control.BeginTransactionAsync();
        await Run(control,$"""
            SET LOCAL migo.tenant_id='{Id(1)}';
            SELECT migo_c2_gate.lock_current_tenant();
            UPDATE migo_c1_read.venue_grant SET active=false,revision=revision+1
                WHERE tenant_id='{Id(1)}' AND account_id='{Id(12)}';
            """);
        var pending = send();
        await using var waiting = new NpgsqlCommand("""
            SELECT EXISTS(SELECT FROM pg_stat_activity
                WHERE usename='channel_writer' AND pg_backend_pid()=ANY(pg_blocking_pids(pid)))
            """,control);
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        while (await waiting.ExecuteScalarAsync(limit.Token) is not true)
            await Task.Delay(10,limit.Token);
        await tx.CommitAsync();
        Require(!await pending,"grant revoked before confirmation");
    }
}
