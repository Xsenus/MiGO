using System.Reflection;
using System.Text.Json;
using MiGO.Api.Modules.LocalClub;
using Npgsql;

static string Required(string name) =>
    Environment.GetEnvironmentVariable(name) ?? throw new InvalidOperationException(name);

if (args is ["--resume"] or ["--resume","--link-staff" or "--unlink-staff" or "--verify-upgrade"])
{
    var limited = new NpgsqlConnectionStringBuilder
    {
        Host="127.0.0.1", Port=int.Parse(Required("CLUB_PORT")), Database="postgres",
        Username="club_restart", Password=Required("CLUB_RESTART_PASSWORD"), SslMode=SslMode.Disable,
        Pooling=false, Timeout=4, CommandTimeout=5
    };
    await using var saved = new NpgsqlConnection(limited.ConnectionString);
    await saved.OpenAsync();
    await using var transaction = await saved.BeginTransactionAsync();
    var format = Required("CLUB_FORMAT") switch
    {
        "local-club/2" => 2, "local-club/3" => 3, "local-club/4" => 4, "local-club/5" => 5,
        _ => throw new InvalidOperationException("Unknown LocalClub format")
    };
    await using var confirm = new NpgsqlCommand("SELECT id=$1 AND format=$2 FROM club.installation",saved);
    confirm.Parameters.AddWithValue(Guid.Parse(Required("CLUB_INSTALLATION")));
    confirm.Parameters.AddWithValue(format);
    if (saved.PostgreSqlVersion.Major!=18 || await confirm.ExecuteScalarAsync() is not true)
        throw new InvalidOperationException("Unknown LocalClub installation");
    if (args is ["--resume","--verify-upgrade"])
    {
        if (format is not (3 or 5) || Environment.GetEnvironmentVariable("CLUB_ROSTER") is not null)
            throw new InvalidOperationException("Expected a copied installation");
        _ = new StaffLinks(Environment.GetEnvironmentVariable("CLUB_STAFF_LINKS"));
        List<(string,string)> checks =
        [
            ("club_runtime","CLUB_PASSWORD"), ("club_login","CLUB_LOGIN_PASSWORD"),
            ("club_play","CLUB_PLAY_PASSWORD"), ("club_dispatch","CLUB_WORKER_PASSWORD")
        ];
        if (format == 5)
            checks.AddRange([("channel_consent","CLUB_CONSENT_PASSWORD"), ("channel_writer","CLUB_WRITER_PASSWORD")]);
        foreach (var (role,variable) in checks)
        {
            limited.Username = role;
            limited.Password = Required(variable);
            await using var check = new NpgsqlConnection(limited.ConnectionString);
            await check.OpenAsync();
        }
    }
    else if (args.Length == 2)
    {
        if (!Console.IsInputRedirected || !Console.IsOutputRedirected ||
            Environment.GetEnvironmentVariable("CLUB_ROSTER") is not null)
            throw new InvalidOperationException("Use the private launcher.");
        limited.Username = "club_login";
        limited.Password = Required("CLUB_LOGIN_PASSWORD");
        await using var issuer = new NpgsqlConnection(limited.ConnectionString);
        await issuer.OpenAsync();
        try
        {
            var codes = JsonSerializer.Deserialize<string[]>(Console.ReadLine() ?? "") ?? [];
            var (groups,summary) = await ClubStore.ApproveLink(issuer,new ClubStaff(),codes,
                args[1]=="--unlink-staff",CancellationToken.None);
            // Validate the entire proposed profile before returning it to the private launcher.
            _ = new StaffLinks(JsonSerializer.Serialize(groups));
            Console.WriteLine(JsonSerializer.Serialize(new { groups,summary }));
        }
        catch (Exception ex) when (ex is ClubFailure or JsonException or NpgsqlException)
        {
            Console.Error.WriteLine("Confirmation refused. No account changed.");
            Environment.ExitCode = 2;
        }
        // The launcher does not start HTTP. Normal reopen will close prior sessions.
        return;
    }
    if (Environment.GetEnvironmentVariable("CLUB_ROSTER") is { } additions)
    {
        await using var add = new NpgsqlCommand("SELECT club.enroll($1::jsonb)",saved);
        add.Parameters.AddWithValue(additions);
        try { await add.ExecuteNonQueryAsync(); }
        catch (PostgresException e) when (e.SqlState == "P0001")
        {
            Console.Error.WriteLine("Roster rejected. Use unique names per role. No new code was activated.");
            Environment.ExitCode = 2;
            return;
        }
    }
    if (format==5)
    {
        await using var exists = new NpgsqlCommand("SELECT to_regclass('club.recovery_group') IS NOT NULL",saved);
        if (await exists.ExecuteScalarAsync() is true)
        {
            var links = new StaffLinks(Environment.GetEnvironmentVariable("CLUB_STAFF_LINKS"));
            await Run(saved,"DELETE FROM club.recovery_group");
            foreach (var group in links.Groups)
            {
                await using var sync = new NpgsqlCommand("""
                    INSERT INTO club.recovery_group(tenant,venue,account_id,leader)
                    SELECT 1,1,member,$1 FROM unnest($2::uuid[]) AS u(member)
                    """,saved);
                sync.Parameters.AddWithValue(group.Credentials[0][0].Account);
                sync.Parameters.AddWithValue(group.Subjects.Select(s=>s.Account).ToArray());
                await sync.ExecuteNonQueryAsync();
            }
        }
    }
    await using var close = new NpgsqlCommand("""
        UPDATE club.tariff_session SET revoked_at=clock_timestamp() WHERE revoked_at IS NULL
        """,saved);
    await close.ExecuteNonQueryAsync();
    await Run(saved,"SELECT club.d2_client_restart()");
    await transaction.CommitAsync();
    Console.WriteLine("LocalClub account store reopened. Prior sessions closed.");
    return;
}

var bootstrap = Required("CLUB_INIT");
if (args is ["--notice-outage"] && (!OperatingSystem.IsLinux() || !Console.IsInputRedirected ||
    !Console.IsOutputRedirected || Required("CLUB_MODE") != "demo" ||
    Environment.GetEnvironmentVariable("CLUB_INSTALLATION") is not null ||
    Environment.GetEnvironmentVariable("CLUB_ROSTER") is not null ||
    !new DirectoryInfo(Required("CLUB_PRIVATE_PATH")).Parent!.Name.StartsWith("migo-outage-", StringComparison.Ordinal)))
    throw new InvalidOperationException("Expected a disposable club for the inbox outage.");
var password = Required("CLUB_PASSWORD");
if (bootstrap.Length != 64 || password.Length != 64 ||
    !bootstrap.All(char.IsAsciiHexDigit) || !password.All(char.IsAsciiHexDigit))
    throw new InvalidOperationException("Run the isolated launcher.");

var settings = new NpgsqlConnectionStringBuilder
{
    Host = "127.0.0.1", Port = int.Parse(Required("CLUB_PORT")), Database = "postgres",
    Username = "init_" + bootstrap[..16], Password = bootstrap, SslMode = SslMode.Disable,
    Pooling = false, Timeout = 3, CommandTimeout = 10
};
await using var init = new NpgsqlConnection(settings.ConnectionString);
await init.OpenAsync();
if (init.PostgreSqlVersion.Major != 18 ||
    !string.Equals((string?)await new NpgsqlCommand("SHOW data_directory",init).ExecuteScalarAsync(),
        Required("CLUB_PRIVATE_PATH"), StringComparison.OrdinalIgnoreCase))
    throw new InvalidOperationException("Expected private PostgreSQL 18 instance.");

// Test controller only. A second process can block D2 while the HTTP
// handlers still see a valid local assignment, device and page nonce.
if (args is ["--staff-fixture", "pending-attendance"] && Environment.GetEnvironmentVariable("CLUB_INSTALLATION") is null)
{
    await CoachPayProof.HoldAttendance(init);
    return;
}
if (args is ["--staff-fixture", "past-lessons"] && Environment.GetEnvironmentVariable("CLUB_INSTALLATION") is null)
{
    await CoachPayProof.PastLessons(init);
    return;
}
if (args is ["--staff-fixture", "pause" or "resume"] && Environment.GetEnvironmentVariable("CLUB_INSTALLATION") is null)
{
    await using var q=new NpgsqlCommand("""
        UPDATE migo_c1_read.tenant_state SET enabled=$1,revision=revision+1
        WHERE tenant=1 AND enabled<>$1 AND NOT EXISTS(SELECT FROM club.installation)
            AND (SELECT count(*)=8 AND count(DISTINCT account_id)=8 AND count(DISTINCT admission_id)=8
                FROM migo_session_store.verified_session WHERE handle IS NOT NULL AND revoked_at IS NULL)
            AND (SELECT count(*)=8 FROM club.tariff_session WHERE staff_id>0 AND revoked_at IS NULL)
            AND (SELECT count(*)=2 AND count(DISTINCT account_id)=2 FROM migo_session_store.verified_session
                WHERE client_device IS NOT NULL AND revoked_at IS NULL)
        """,init);
    q.Parameters.AddWithValue(args[1]=="resume");
    if (await q.ExecuteNonQueryAsync()!=1) throw new InvalidOperationException("Unexpected staff fixture or leaked device.");
    return;
}

if (args is ["--cutover-receipts",var firstId,var secondId])
{
    // Independent process and fresh connection, after both HTTP writes, retries and stop.
    await using var q=new NpgsqlCommand("""
        WITH saved AS (
            SELECT e.id, e.starts, e.price, r.tariff_revision,
                r.snapshot=to_jsonb(e)||jsonb_build_object('pricing',jsonb_build_object(
                    'format',1,'tenant',1,'venue',1,'entry',e.id,'version',e.version,
                    'tariffRevision',r.tariff_revision,'amounts',jsonb_build_object(
                        'currency','RUB','court',CASE WHEN e.id=$1 THEN 128000 ELSE 114444 END,
                        'coach',50000,'total',e.price))) AS exact
            FROM club.receipt r JOIN club.entry e ON (e.tenant,e.venue,e.id)=(r.tenant,r.venue,r.entry_id)
            WHERE r.tenant=1 AND r.venue=1 AND r.actor='player' AND r.action='book'
              AND e.court=2 AND e.coach AND e.customer='player' AND e.status='confirmed'
              AND (e.starts AT TIME ZONE 'Asia/Novosibirsk')::time='15:00'::time
        )
        SELECT (SELECT count(*) FROM club.receipt WHERE action='book')=2
           AND (SELECT count(*) FROM saved)=2
           AND EXISTS(SELECT FROM saved a CROSS JOIN saved b
             WHERE a.id=$1 AND b.id=$2 AND a.exact AND b.exact
               AND a.tariff_revision=2 AND a.price=178000 AND b.tariff_revision=3 AND b.price=164444
               AND b.starts-a.starts=interval '24 hours')
           AND (SELECT count(*) FROM club.tariff_log WHERE tenant=1 AND venue=1)=15
        """,init);
    q.Parameters.AddWithValue(Guid.Parse(firstId));
    q.Parameters.AddWithValue(Guid.Parse(secondId));
    if(await q.ExecuteScalarAsync() is not true) throw new InvalidOperationException("Stored cutover receipts changed.");
    Console.WriteLine("Tariff cutover: fresh PG18 connection, two exact booking snapshots, 178000 v2 and 164444 v3, stop, audit and replay OK.");
    Console.WriteLine("Receipt prices: exact court and coach amounts in both snapshots after reprice and stop.");
    return;
}

static async Task Run(NpgsqlConnection connection, string sql) =>
    await new NpgsqlCommand(sql, connection).ExecuteNonQueryAsync();

using var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream("fixture.sql")!;
using var fixture = new StreamReader(stream);
using var receiptIndexes = new StreamReader(Assembly.GetExecutingAssembly().GetManifestResourceStream("receipt-indexes.sql")!);
await using (var setup = await init.BeginTransactionAsync())
{
    await Run(init, await fixture.ReadToEndAsync());
    // Measure both layouts on the very same rows in the disposable profile only.
    if (args is not ["--receipt-read"]) await Run(init, await receiptIndexes.ReadToEndAsync());
    using var paymentSql = new StreamReader(Assembly.GetExecutingAssembly().GetManifestResourceStream("payments.sql")!);
    await Run(init, await paymentSql.ReadToEndAsync());
    using var refundSql = new StreamReader(Assembly.GetExecutingAssembly().GetManifestResourceStream("refunds.sql")!);
    await Run(init, await refundSql.ReadToEndAsync());
    using var reportSql = new StreamReader(Assembly.GetExecutingAssembly().GetManifestResourceStream("reports.sql")!);
    await Run(init, await reportSql.ReadToEndAsync());
    using var playSql = new StreamReader(Assembly.GetExecutingAssembly().GetManifestResourceStream("play.sql")!);
    await Run(init, await playSql.ReadToEndAsync());
    using var issues = new StreamReader(Assembly.GetExecutingAssembly().GetManifestResourceStream("issue-journal.sql")!);
    await Run(init, await issues.ReadToEndAsync());
    using var pages = new StreamReader(Assembly.GetExecutingAssembly().GetManifestResourceStream("finance-page.sql")!);
    await Run(init, await pages.ReadToEndAsync());
    using var issuePage = new StreamReader(Assembly.GetExecutingAssembly().GetManifestResourceStream("issue-page.sql")!);
    await Run(init, await issuePage.ReadToEndAsync());
    using var cashSql = new StreamReader(Assembly.GetExecutingAssembly().GetManifestResourceStream("cash-receipts.sql")!);
    await Run(init, await cashSql.ReadToEndAsync());
    using var refundReport = new StreamReader(Assembly.GetExecutingAssembly().GetManifestResourceStream("refund-report.sql")!);
    await Run(init, await refundReport.ReadToEndAsync());
    using var cashReviewSql = new StreamReader(Assembly.GetExecutingAssembly().GetManifestResourceStream("cash-review.sql")!);
    await Run(init, await cashReviewSql.ReadToEndAsync());
    using var ownerCashSql = new StreamReader(Assembly.GetExecutingAssembly().GetManifestResourceStream("owner-cash.sql")!);
    await Run(init, await ownerCashSql.ReadToEndAsync());
    using var totals = new StreamReader(Assembly.GetExecutingAssembly().GetManifestResourceStream("complete-review.sql")!);
    await Run(init, await totals.ReadToEndAsync());
    using var directorySql = new StreamReader(Assembly.GetExecutingAssembly().GetManifestResourceStream("directory.sql")!);
    await Run(init, await directorySql.ReadToEndAsync());
    using var tariffs = new StreamReader(Assembly.GetExecutingAssembly().GetManifestResourceStream("tariffs.sql")!);
    await Run(init, await tariffs.ReadToEndAsync());
    foreach (var name in new[] { "identity.sql", "staff.sql", "d2.sql", "staff-roles.sql", "staff-devices.sql", "staff-reissue.sql", "coach-pay.sql", "staff-history.sql", "dispute-decisions.sql", "owner-decisions.sql", "owner-dispute-page.sql" })
    {
        using var resource = new StreamReader(Assembly.GetExecutingAssembly().GetManifestResourceStream(name)!);
        await Run(init, await resource.ReadToEndAsync());
    }
    if (Environment.GetEnvironmentVariable("CLUB_ROSTER") is { } roster)
    {
        bool channels = Required("CLUB_FORMAT") == "local-club/5";
        if (channels)
        {
            await using var keys = new NpgsqlCommand("""
                SELECT set_config('club.consent_pass',$1,true),set_config('club.writer_pass',$2,true)
                """,init);
            keys.Parameters.AddWithValue(Required("CLUB_CONSENT_PASSWORD"));
            keys.Parameters.AddWithValue(Required("CLUB_WRITER_PASSWORD"));
            await keys.ExecuteNonQueryAsync();
            foreach (var resource in new[] { "consent.sql", "channel-links.sql", "link-status.sql", "link-reader.sql", "channel-removal.sql", "channel-login.sql", "channel-recovery.sql" })
            {
                using var sql = new StreamReader(Assembly.GetExecutingAssembly().GetManifestResourceStream(resource)!);
                await Run(init,await sql.ReadToEndAsync());
            }
        }
        await using var login = new NpgsqlCommand("SELECT set_config('club.login_pass',$1,true)",init);
        login.Parameters.AddWithValue(Required("CLUB_LOGIN_PASSWORD"));
        await login.ExecuteNonQueryAsync();
        await using var staff = new NpgsqlCommand("SELECT club.enroll($1::jsonb)",init);
        staff.Parameters.AddWithValue(roster);
        await staff.ExecuteNonQueryAsync();
        if (Environment.GetEnvironmentVariable("CLUB_INSTALLATION") is { } installation)
        {
            await using var mark = new NpgsqlCommand("""
                INSERT INTO club.installation(id,format) VALUES($1,$3)
                RETURNING set_config('club.restart_pass',$2,true)
                """,init);
            mark.Parameters.AddWithValue(Guid.Parse(installation));
            mark.Parameters.AddWithValue(Required("CLUB_RESTART_PASSWORD"));
            mark.Parameters.AddWithValue(channels ? 5 : 3);
            await mark.ExecuteNonQueryAsync();
            await Run(init, """
                DO $$ BEGIN
                  EXECUTE format('ALTER ROLE club_restart PASSWORD %L',current_setting('club.restart_pass'));
                END $$;
                """);
        }
        await Run(init, """
            DO $$ BEGIN
              EXECUTE format('ALTER ROLE club_login PASSWORD %L',current_setting('club.login_pass'));
            END $$;
            """);
    }
    await using var play = new NpgsqlCommand("SELECT set_config('club.play_pass',$1,true)", init);
    play.Parameters.AddWithValue(Required("CLUB_PLAY_PASSWORD"));
    await play.ExecuteNonQueryAsync();
    await using var set = new NpgsqlCommand("SELECT set_config('club.pass',$1,true)", init);
    set.Parameters.AddWithValue(password);
    await set.ExecuteNonQueryAsync();
    await Run(init, """
        DO $$ BEGIN
          EXECUTE format('ALTER ROLE club_runtime PASSWORD %L',current_setting('club.pass'));
          EXECUTE format('ALTER ROLE club_play PASSWORD %L',current_setting('club.play_pass'));
        END $$;
        """);
    await setup.CommitAsync();
}

var bootstrapSettings = new NpgsqlConnectionStringBuilder(settings.ConnectionString) { Pooling=true,MaxPoolSize=8 };
settings.Username = "club_runtime";
settings.Password = password;
settings.Pooling = true;
settings.MaxPoolSize = 1;
await using var pool = NpgsqlDataSource.Create(settings.ConnectionString);
async Task ConfigureDispatch()
{
    await InstallInbox(init);
    if (Environment.GetEnvironmentVariable("CLUB_ROSTER") is not null)
    {
        using var review = new StreamReader(Assembly.GetExecutingAssembly().GetManifestResourceStream("notice-review.sql")!);
        await Run(init,await review.ReadToEndAsync());
        using var page = new StreamReader(Assembly.GetExecutingAssembly().GetManifestResourceStream("notice-page.sql")!);
        await Run(init,await page.ReadToEndAsync());
    }
    await using (var setDispatch = new NpgsqlCommand("SELECT set_config('club.worker_pass',$1,false)",init))
    {
        setDispatch.Parameters.AddWithValue(Required("CLUB_WORKER_PASSWORD"));
        await setDispatch.ExecuteNonQueryAsync();
    }
    await Run(init,"""
        DO $$ BEGIN
          EXECUTE format('ALTER ROLE club_dispatch PASSWORD %L',current_setting('club.worker_pass'));
        END $$;
        """);
}

if (args is ["--notice-outage"])
{
    await ConfigureDispatch();
    var dispatchSettings = new NpgsqlConnectionStringBuilder(settings.ConnectionString)
        { Username="club_dispatch",Password=Required("CLUB_WORKER_PASSWORD"),MaxPoolSize=2,Timeout=4,CommandTimeout=5 };
    var playSettings = new NpgsqlConnectionStringBuilder(settings.ConnectionString)
        { Username="club_play",Password=Required("CLUB_PLAY_PASSWORD"),MaxPoolSize=6,Timeout=4,CommandTimeout=5 };
    await using var notifications = NpgsqlDataSource.Create(dispatchSettings.ConnectionString);
    await using var playPool = NpgsqlDataSource.Create(playSettings.ConnectionString);
    await NoticeOutageProof.Run(init, notifications, playPool);
    await NoticeIsolationProof.Run(init, dispatchSettings.ConnectionString, playSettings.ConnectionString);
    return;
}

if (args is ["--receipt-read"])
{
    if (Environment.GetEnvironmentVariable("CLUB_INSTALLATION") is not null ||
        Environment.GetEnvironmentVariable("CLUB_MODE") != "demo")
        throw new InvalidOperationException("Expected a disposable club");
    await ReceiptReadProof.Run(pool, init, await receiptIndexes.ReadToEndAsync());
    return;
}

if (args is ["--finance-pressure", "quiet" or "export" or "bounded"])
{
    if (Environment.GetEnvironmentVariable("CLUB_INSTALLATION") is not null)
        throw new InvalidOperationException("Expected a disposable club");
    foreach (var resource in new[] { "finance-read.sql", "finance-states.sql" })
    {
        using var sql = new StreamReader(Assembly.GetExecutingAssembly().GetManifestResourceStream(resource)!);
        await Run(init,await sql.ReadToEndAsync());
    }
    await ConfigureDispatch();
    var reportPool = new NpgsqlConnectionStringBuilder(settings.ConnectionString) { MaxPoolSize=4 };
    var noticePool = new NpgsqlConnectionStringBuilder(settings.ConnectionString)
        { Username="club_dispatch",Password=Required("CLUB_WORKER_PASSWORD"),MaxPoolSize=1 };
    await using var shared = NpgsqlDataSource.Create(reportPool.ConnectionString);
    await using var notices = NpgsqlDataSource.Create(noticePool.ConnectionString);
    await FinancePressure.Run(shared,notices,init,args[1]);
    return;
}

if (args is ["--tariff-sites"])
{
    await using var revoker = new NpgsqlConnection(bootstrapSettings.ConnectionString);
    await TariffSiteProof.Run(pool,init,revoker);
    await InstallInbox(init);
    await LessonIntervalProof.Run(pool,init);
    await CalendarPolicyProof.Run(pool,init);
    return;
}

const string insert = """
    INSERT INTO club.entry(tenant,venue,id,customer,court,coach,starts,ends,price,status,payment,version)
    VALUES(1,1,gen_random_uuid(),'player',1,true,'2001-01-01 09:00Z','2001-01-01 10:00Z',120000,'confirmed','unpaid',1);
    """;
const string rows = "SELECT count(*)::int FROM club.entry";
static async Task Check(NpgsqlConnection c, string sql, object expected)
{
    if (!Equals(expected, await new NpgsqlCommand(sql,c).ExecuteScalarAsync()))
        throw new InvalidOperationException("Fixture isolation assertion failed.");
}

// Detect a broader grant before any staff login is used. D2 has no HTTP
// writer, and only the trigger owner can issue facts or close an admission.
await Check(init,"""
    WITH logins AS (
        SELECT oid,rolsuper,rolbypassrls FROM pg_roles WHERE rolname IN ('club_login','club_runtime','club_play')
    ), facts AS (
        SELECT oid,relrowsecurity,relforcerowsecurity FROM pg_class WHERE relnamespace IN (
            'migo_session_store'::regnamespace,'migo_c1_read'::regnamespace,'migo_d2_scope'::regnamespace)
            AND relkind='r'
    )
    SELECT count(*)=15 AND bool_and(f.relrowsecurity AND f.relforcerowsecurity AND NOT r.rolsuper AND NOT r.rolbypassrls
        AND NOT has_any_column_privilege(r.oid,f.oid,'INSERT,UPDATE,REFERENCES')
        AND NOT has_table_privilege(r.oid,f.oid,'DELETE,TRUNCATE,TRIGGER')
        AND NOT has_column_privilege(r.oid,'migo_session_store.verified_session','handle','SELECT')
        AND NOT has_column_privilege(r.oid,'migo_session_store.verified_session','client_device','SELECT')
        AND NOT has_function_privilege(r.oid,'club.d2_client_restart()','EXECUTE')
        AND has_function_privilege(r.oid,'club.d2_client_open(uuid,integer)','EXECUTE')=(r.oid='club_runtime'::regrole)
        AND NOT has_function_privilege(r.oid,'club.d2_assign()','EXECUTE')
        AND NOT has_function_privilege(r.oid,'club.d2_device()','EXECUTE')
        AND NOT pg_has_role(r.oid,'club_d2_issuer','MEMBER')
        AND NOT pg_has_role(r.oid,'club_role_list','MEMBER')
        AND NOT pg_has_role(r.oid,'club_history_reader','MEMBER')
        AND NOT has_any_column_privilege(r.oid,'club.staff_event','SELECT')
        AND NOT has_any_column_privilege(r.oid,'club.shift_event','SELECT')
        AND NOT has_any_column_privilege(r.oid,'club.history_policy','SELECT,UPDATE')
        AND NOT has_table_privilege(r.oid,'club.history_policy','DELETE,TRUNCATE')
        AND has_function_privilege(r.oid,'club.staff_history(int,int,text,text,int,int)','EXECUTE')=(r.oid='club_runtime'::regrole)
        AND NOT has_any_column_privilege(r.oid,'club.staff_identity','INSERT,UPDATE,REFERENCES')
        AND NOT has_table_privilege(r.oid,'club.staff_identity','DELETE,TRUNCATE,TRIGGER')
        AND has_function_privilege(r.oid,'club.login_roles()','EXECUTE')=(r.oid='club_login'::regrole)
        AND has_function_privilege(r.oid,'club.staff_roles()','EXECUTE')=(r.oid='club_login'::regrole))
    FROM logins r CROSS JOIN facts f
    """,true);

if (Required("CLUB_FORMAT")=="local-club/5")
{
    await Check(init,"""
        SELECT count(*)=2 AND bool_and(NOT rolsuper AND NOT rolbypassrls
            AND NOT has_schema_privilege(oid,'club','USAGE')
            AND NOT has_any_column_privilege(oid,'migo_session_store.verified_session','INSERT,UPDATE')
            AND NOT has_column_privilege(oid,'migo_session_store.verified_session','handle','SELECT')
            AND NOT has_column_privilege(oid,'migo_session_store.verified_session','client_device','SELECT')
            AND NOT has_table_privilege(oid,'migo_channel.installation','INSERT,DELETE,UPDATE')
            AND has_any_column_privilege(oid,'migo_channel.intent','INSERT')=(rolname='channel_consent')
            AND has_any_column_privilege(oid,'migo_channel.withdrawal','INSERT')=(rolname='channel_consent')
            AND has_any_column_privilege(oid,'migo_channel.binding','INSERT')=(rolname='channel_writer')
            AND has_any_column_privilege(oid,'migo_channel.consumed','INSERT')=(rolname='channel_writer'))
        FROM pg_roles WHERE rolname IN ('channel_consent','channel_writer')
        """,true);
    await Check(init,"""
        SELECT count(*)=5 AND bool_and(relrowsecurity AND relforcerowsecurity AND
            NOT has_any_column_privilege('club_runtime',oid,'SELECT,INSERT,UPDATE,REFERENCES') AND
            NOT has_table_privilege('club_runtime',oid,'DELETE,TRUNCATE,TRIGGER'))
        FROM pg_class WHERE relnamespace='migo_channel'::regnamespace AND relkind='r'
        """,true);
    await Check(init,"""
        SELECT count(*)=5 AND bool_and(
            NOT has_table_privilege(oid,'migo_channel.binding','DELETE,TRUNCATE,TRIGGER')
            AND NOT has_any_column_privilege(oid,'club.channel_removal','SELECT,INSERT,UPDATE,REFERENCES')
            AND NOT has_table_privilege(oid,'club.channel_removal','DELETE,TRUNCATE,TRIGGER')
            AND NOT has_any_column_privilege(oid,'club.channel_policy','UPDATE,REFERENCES')
            AND NOT has_table_privilege(oid,'club.channel_policy','DELETE,TRUNCATE,TRIGGER')
            AND has_any_column_privilege(oid,'club.channel_policy','INSERT')=(rolname='club_runtime')
            AND NOT has_any_column_privilege(oid,'club.channel_login','UPDATE,REFERENCES')
            AND NOT has_table_privilege(oid,'club.channel_login','DELETE,TRUNCATE,TRIGGER')
            AND has_any_column_privilege(oid,'club.channel_login','INSERT')=(rolname='club_runtime')
            AND has_column_privilege(oid,'club.channel_login','rules','SELECT')=(rolname='club_runtime')
            AND NOT has_column_privilege(oid,'club.channel_login','account_id','SELECT')
            AND NOT has_column_privilege(oid,'club.channel_login','session_id','SELECT')
            AND has_function_privilege(oid,'club.remove_channel(text,uuid,int)','EXECUTE')=(rolname='club_login')
            AND NOT pg_has_role(oid,'club_channel_guard','MEMBER'))
        FROM pg_roles WHERE rolname IN ('club_login','club_runtime','club_play','channel_consent','channel_writer')
        """,true);
    await Check(init,"""
        SELECT count(*)=3 AND bool_and(relrowsecurity AND relforcerowsecurity
            AND NOT rolcanlogin AND NOT rolsuper AND NOT rolbypassrls)
        FROM pg_class CROSS JOIN pg_roles WHERE rolname='club_channel_guard'
            AND pg_class.oid IN ('club.channel_policy'::regclass,'club.channel_removal'::regclass,'club.channel_login'::regclass)
        """,true);
    await using var missing = await init.BeginTransactionAsync();
    await Run(init,"SET LOCAL ROLE channel_consent");
    await Check(init,"SELECT count(*)::int FROM migo_channel.installation",0);
    await Run(init,"RESET ROLE; SET LOCAL ROLE club_runtime");
    await Check(init,"SELECT count(*)::int FROM club.link_status()",0);
    await Check(init,"SELECT count(revision)::int FROM club.channel_policy",0);
    await Check(init,"SELECT count(revision)::int FROM club.channel_login WHERE revision=1 AND rules='{}'",1);
    await Check(init,"SELECT count(revision)::int FROM club.channel_login WHERE tenant<>1",0);
    await missing.RollbackAsync();
}
else await Check(init,"SELECT to_regnamespace('migo_channel') IS NULL",true);

// Matching IDs and different credentials in three scopes. All probes roll back together.
await using (var probe = await init.BeginTransactionAsync())
{
    await Run(init, """
        INSERT INTO club.staff_assignment(tenant,venue,actor,staff_id,display_name)
            SELECT tenant,venue,actor,2000000000,tenant::text||venue::text FROM club.access WHERE actor='coach';
        INSERT INTO club.staff_identity(tenant,venue,identity_id,digest)
            SELECT tenant,venue,'aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa',decode(repeat(display_name,32),'hex')
            FROM club.staff_assignment WHERE staff_id=2000000000;
        INSERT INTO club.staff_assignment(tenant,venue,actor,staff_id,display_name)
            VALUES(1,1,'finance',2000000001,'11');
        INSERT INTO club.staff_account(tenant,venue,actor,staff_id,identity_id)
            SELECT tenant,venue,actor,staff_id,'aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa'
            FROM club.staff_assignment WHERE staff_id>=2000000000;
        INSERT INTO club.coach_calendar(tenant,venue,staff_id)
            SELECT tenant,venue,staff_id FROM club.staff_assignment WHERE staff_id=2000000000;
        SET LOCAL ROLE club_login;
        SELECT set_config('club.login_digest',repeat('11',32),true);
        """);
    foreach (var (tenant,venue) in new[] { (1,1),(1,2),(2,1) })
    {
        await Run(init,$"SET LOCAL club.tenant='{tenant}';SET LOCAL club.venue='{venue}';SET LOCAL ROLE club_login");
        await Check(init,"SELECT count(*)::int FROM club.staff_account",tenant==1 && venue==1 ? 2 : 0);
        await Check(init,"SELECT count(*)::int FROM club.staff_identity",tenant==1 && venue==1 ? 1 : 0);
        await Check(init,"SELECT club.staff_roles() IS NULL",true);
        await Check(init,"SELECT coalesce(club.login_roles()=ARRAY['coach','finance'],false)",tenant==1 && venue==1);
        await Run(init,"RESET ROLE;SET LOCAL ROLE club_runtime;SET LOCAL club.actor='player'");
        await Check(init,"SELECT label FROM club.coaches() WHERE person=2000000000",$"{tenant}{venue}");
        await Check(init,"SELECT count(*)::int FROM club.coach_calendar",0);
        await Run(init,"SET LOCAL club.actor='coach';SET LOCAL club.staff_id='2000000000'");
        await Check(init,"SELECT count(*)::int FROM club.coaches()",1);
        await Run(init,"RESET ROLE");
    }
    await Run(init,"""
        UPDATE migo_c1_read.tenant_state SET enabled=false WHERE tenant=1;
        SET LOCAL club.tenant='1'; SET LOCAL club.venue='1'; SET LOCAL ROLE club_login;
        """);
    await Check(init,"SELECT club.login_roles() IS NULL",true);
    await probe.RollbackAsync();
}
Console.WriteLine("Personal schedules: login digest, projections and roster isolated across two clubs and a branch.");

int? pid = null;
async Task Probe(int tenant, int venue, string profile, int visible, string? sql = null,
    string? failure = null, bool commit = false, bool report = false, Guid? staff = null, bool accessRevoked = false)
{
    await using var c = await pool.OpenConnectionAsync();
    pid ??= c.ProcessID;
    if (pid != c.ProcessID) throw new InvalidOperationException("Expected connection reuse.");
    await using var tx = await c.BeginTransactionAsync();
    await Check(c, rows, 0);
    await Check(c, "SELECT NOT (rolsuper OR rolbypassrls) FROM pg_roles WHERE rolname=current_user", true);
    await using var bind = new NpgsqlCommand("""
        SELECT set_config('club.tenant',$1,true),set_config('club.venue',$2,true),set_config('club.actor',$3,true)
        """,c);
    bind.Parameters.AddWithValue(tenant.ToString());
    bind.Parameters.AddWithValue(venue.ToString());
    bind.Parameters.AddWithValue(profile);
    await bind.ExecuteNonQueryAsync();
    if(staff is Guid handle) await BindStaff(c,handle);
    await Check(c, rows, visible);
    if (profile is "admin" or "player" or "guest" or "owner" && visible > 0)
    {
        await Check(c, "SELECT count(*)::int FROM club.options",1);
        await Check(c, "SELECT local_pay FROM club.options",tenant==1);
        await Check(c, "SELECT sms FROM club.options",venue==1);
    }
    await Check(c, "SELECT count(*)::int FROM club.busy(1,1,'2001-01-01 09:00Z','2001-01-01 10:00Z')",
        tenant == 1 && venue == 1 && (visible > 0 || profile == "guest") ? 1 : 0);
    await Check(c, "SELECT count(*)::int FROM club.receipt",
        tenant == 1 && venue == 1 && profile == "player" && visible > 0 ? 1 : 0);
    await Check(c, "SELECT count(*)::int FROM club.court_hours(1,1,'2001-01-01 09:00Z','2001-01-01 10:00Z')",
        profile == "owner" && report ? 1 : 0);
    await Check(c, "SELECT count(*)::int FROM club.reconciliation(1,1,'2001-01-01 09:00Z','2001-01-01 10:00Z')",
        profile == "finance" && report ? 1 : 0);
    const string summary = " FROM club.review_totals(1,1,'2001-01-01 00:00 Asia/Novosibirsk','2001-01-02 00:00 Asia/Novosibirsk')";
    // Even an empty day has a totals row. A denied request has none.
    bool canRead = profile == "owner" && tenant == 1 && venue == 1 && !accessRevoked;
    await Check(c, "SELECT count(*)::int" + summary + " WHERE reason IS NULL", canRead ? 1 : 0);
    if (profile == "owner" && report)
    {
        await Check(c,"SELECT count(*)::int" + summary.Replace("(1,1,","(1,2,"),0);
        await Check(c,"SELECT count(*)::int" + summary.Replace("(1,1,","(2,1,"),0);
        await Check(c,"SELECT count(*)::int" + summary.Replace("00:00 Asia","01:00 Asia"),0);
        await Check(c,"SELECT count(*)::int" + summary.Replace("2001-01-02","2001-01-03"),0);
    }
    if (sql is not null)
    {
        try
        {
            await Run(c, sql);
            if (failure is not null) throw new InvalidOperationException("Expected SQL denial.");
        }
        catch (PostgresException e) when (failure == e.SqlState) { }
    }
    if (commit) await tx.CommitAsync();
    else await tx.RollbackAsync();
}

await Probe(1,1,"player",0,insert.Replace(":00Z",":30Z"),"23514");
await Probe(1,1,"player",0,insert.Replace("09:00Z","18:00Z").Replace("10:00Z","19:00Z"),"23514");
await Probe(1,1,"player",0,insert + """
    INSERT INTO club.receipt(tenant,venue,actor,request_id,fingerprint,action,entry_id,version,snapshot)
    SELECT 1,1,'player',gen_random_uuid(),decode(repeat('00',32),'hex'),'book',id,version,to_jsonb(e)
    FROM club.entry e;
    """,commit:true);
await Probe(1,2,"admin",0,insert,"42501");
await Probe(2,1,"admin",0,insert,"42501");
await Probe(1,2,"player",0,insert.Replace("VALUES(1,1,", "VALUES(1,2,"),commit:true);
await Probe(2,1,"player",0,insert.Replace("VALUES(1,1,", "VALUES(2,1,"),commit:true);
await Probe(1,2,"player",1);
await Probe(2,1,"player",1);
await Probe(1,1,"guest",0);
await Probe(1,1,"admin",1,"SELECT * FROM club.profile_event","42501");
await Probe(1,1,"admin",1,"UPDATE club.access SET archived=true","42501");
await using (var c = await pool.OpenConnectionAsync())
await using (var tx = await c.BeginTransactionAsync())
{
    await Run(c, "SET LOCAL club.tenant='1'; SET LOCAL club.venue='1'; SET LOCAL club.actor='player'");
    await Check(c,"SELECT count(*)::int FROM club.directory_items(1,1)",0);
    const string history = "SELECT count(*)::int FROM club.customer_history(1,1,'player','visits','infinity',100)";
    await Check(c,history,0);
    const string archive = "SELECT club.change_card(1,1,'player',1,true,'request','20000000-0000-0000-0000-000000000033')";
    const string outcome = "SELECT count(*)::int FROM club.card_outcome(1,1,'20000000-0000-0000-0000-000000000033')";
    await Check(c,archive,"denied");
    await Run(c, "SET LOCAL club.actor='admin'");
    await Check(c,"SELECT count(*)::int FROM club.directory_items(1,1)",4);
    await Check(c,"SELECT count(*)::int FROM club.directory_items(1,2)",0);
    await Check(c,"SELECT count(*)::int FROM club.directory_items(2,1)",0);
    foreach (var page in new[] {history, history.Replace("'visits'", "'events'")})
    {
        await Check(c,page,1);
        await Check(c,page.Replace("1,1,", "1,2,"),0);
        await Check(c,page.Replace("1,1,", "2,1,"),0);
        await Check(c,page.Replace("'player'", "'coach'"),0);
    }
    await Check(c,archive.Replace("1,1,","1,2,"),"denied");
    await Check(c,archive.Replace("1,1,","2,1,"),"denied");
    await Run(c,"SET LOCAL club.staff_id='3'");
    await Check(c,outcome,0);
    await Check(c,archive,"applied");
    await Check(c,outcome+" WHERE subject='player' AND revision=2 AND archived",1);
    await Check(c,outcome.Replace("1,1,","1,2,"),0);
    await Check(c,outcome.Replace("1,1,","2,1,"),0);
    await Run(c,"SET LOCAL club.staff_id='4'");
    await Check(c,outcome,0);
    await Run(c,"SET LOCAL club.staff_id='3'; SET LOCAL club.actor='owner'");
    await Check(c,outcome,0);
    await Run(c,"SET LOCAL club.actor='admin'; SET LOCAL club.staff_id='0'");
    await Check(c,outcome,0);
    await Check(c,"SELECT NOT club.admit_profile(1,1,'player')",true);
    await Check(c,"SELECT archived AND jsonb_array_length(events)=1 AND jsonb_array_length(visits)=1 FROM club.directory_items(1,1) WHERE subject='player'",true);
    await Run(c,"SET LOCAL club.venue='2'");
    await Check(c,"SELECT NOT archived AND revision=1 AND events='[]' FROM club.directory_items(1,2) WHERE subject='player'",true);
    await Check(c,history,0);
    await Check(c,"SELECT revision=1 AND items='[]' FROM club.customer_history(1,2,'player','events','infinity',100)",true);
    await Run(c,"SET LOCAL club.tenant='2'; SET LOCAL club.venue='1'");
    await Check(c,history,0);
    await Check(c,"SELECT revision=1 AND items='[]' FROM club.customer_history(2,1,'player','events','infinity',100)",true);
    await tx.RollbackAsync();
}
await Probe(1,1,"coach",1,insert,"42501");
await Probe(1,1,"player",1,insert,"23P01");
const string saveOptions = """
    INSERT INTO club.options(tenant,venue,actor,revision,access_version,request_id,email,sms,require_code,local_pay,yookassa,tbank)
    VALUES(1,1,'owner',2,1,gen_random_uuid(),true,true,false,true,false,false)
    """;
await Probe(1,1,"player",1,saveOptions,"42501");
await Probe(1,1,"admin",1,saveOptions,"42501");
await Probe(2,1,"owner",0,saveOptions,"42501");
await Probe(1,2,"owner",0,saveOptions,"42501");
await Probe(1,1,"admin",1,"SELECT * FROM club.game","42501");
await Probe(1,1,"player",1,"SELECT * FROM club.game_refund","42501");
await Probe(1,1,"admin",1,"SELECT * FROM club.court_line","42501");
await Probe(1,1,"guest",0,"SELECT * FROM club.line_log","42501");
await Probe(1,1,"finance",0,"SELECT * FROM club.payment_evidence","42501",report:true);
await Probe(1,1,"finance",0,"SELECT * FROM club.play_log","42501",report:true);
await Probe(1,1,"finance",0,"SELECT * FROM club.game_refund","42501",report:true);
await Probe(1,1,"finance",0,"SELECT * FROM club.game_refund_ack","42501",report:true);
await Run(init, """
    INSERT INTO club.game(tenant,venue,id,starts,court,coach,revision,roster)
    SELECT tenant,venue,id,starts,court,coach,1,'{}'::jsonb FROM club.entry;
    INSERT INTO club.game_refund(tenant,venue,game_id,seat_id,customer,amount,release_revision)
    SELECT tenant,venue,id,gen_random_uuid(),'player',100,2 FROM club.game;
    INSERT INTO club.court_line(tenant,venue,id,starts,court,coach,policy,waiting,revision,offer_id,offered_to,expires)
    SELECT tenant,venue,id,'2099-01-01 09:00Z',court,coach,'{"Order":"manual"}','{}',1,
        '00000000-0000-0000-0000-000000000001','guest','2099-01-01 08:00Z' FROM club.game;
    INSERT INTO club.line_log(tenant,venue,actor,request_id,fingerprint,line_id)
    SELECT tenant,venue,'guest',gen_random_uuid(),decode(repeat('00',32),'hex'),id FROM club.game;
    """);
var games = new NpgsqlConnectionStringBuilder(settings.ConnectionString)
    { Username="club_play", Password=Required("CLUB_PLAY_PASSWORD"), Pooling=false };
await using (var play = new NpgsqlConnection(games.ConnectionString))
{
    await play.OpenAsync();
    await Check(play,"SELECT count(*)::int FROM club.game",0);
    await Check(play,"SELECT count(*)::int FROM club.court_line",0);
    await Run(play,"SET club.tenant='1'; SET club.venue='1'; SET club.actor='player'");
    await Check(play,"SELECT count(*)::int FROM club.game",1);
    await Check(play,"SELECT count(*)::int FROM club.game WHERE tenant=2 OR venue=2",0);
    await Check(play,"SELECT sum(amount)::int FROM club.game_refund",100);
    await Check(play,"SELECT count(*)::int FROM club.court_line",1);
    await Check(play,"SELECT count(*)::int FROM club.line_log",0);
    const string claim = "SELECT club.claim_offer('2099-01-01 09:00Z',1,true,'00000000-0000-0000-0000-000000000001')";
    await Check(play,claim,false);
    await Check(play,"WITH q AS (UPDATE club.court_line SET revision=2 WHERE tenant=2 OR venue=2 RETURNING 1) SELECT count(*)::int FROM q",0);
    await Check(play,"WITH q AS (UPDATE club.game SET revision=2 WHERE tenant=2 OR venue=2 RETURNING 1) SELECT count(*)::int FROM q",0);
    await Run(play,"SET club.actor='guest'");
    await Check(play,"SELECT count(*)::int FROM club.line_log",1);
    await Check(play,"SELECT count(*)::int FROM club.game_refund",0);
    await Run(init,"UPDATE club.access SET enabled=false WHERE actor='guest' AND tenant=1 AND venue=1");
    await Check(play,claim,false);
    await Check(play,"SELECT count(*)::int FROM club.court_line",0);
    await Check(play,"SELECT count(*)::int FROM club.game",0);
    await Run(init,"UPDATE club.access SET enabled=true WHERE actor='guest' AND tenant=1 AND venue=1");
    await using (var tx = await play.BeginTransactionAsync())
    {
        await Check(play,claim,true);
        await Check(play,claim,false);
        await tx.RollbackAsync();
    }
    await Check(play,claim,true);
    await Check(init,"SELECT count(*)::int FROM club.court_line WHERE offer_id IS NOT NULL AND revision=1",2);
    await Run(init,"UPDATE club.court_line SET expires='2001-01-01 09:00Z' WHERE tenant=2");
    await Run(play,"SET club.tenant='2'");
    await Check(play,claim,false);
}
if (args.Length == 0 && Environment.GetEnvironmentVariable("CLUB_MODE") == "demo" &&
    Environment.GetEnvironmentVariable("CLUB_INSTALLATION") is null)
{
    await GameDeadlineProof.Run(init, games);
    await GameCutoffProof.Run(init, games);
    await GamePagePressure.Run(init, games, bootstrapSettings);
    await GameDecisionProof.Run(init, games);
    await CourtDeadlineProof.Run(init, games);
    await CourtContentionProof.Run(init, games);
}
await Run(init,"DELETE FROM club.line_log; DELETE FROM club.court_line; DELETE FROM club.game_refund; DELETE FROM club.game");
// Separate payment and refund evidence in two clubs and two venues, using the same seat ID.
const string paidSeatFixture = """
    INSERT INTO club.access(tenant,venue,actor,enabled) VALUES (2,1,'openplay',false),(1,2,'openplay',false);
    INSERT INTO club.entry(tenant,venue,id,customer,court,coach,starts,ends,price,status,payment,version)
    SELECT tenant,venue,gen_random_uuid(),'openplay',2,false,'2001-01-01 10:00Z','2001-01-01 11:00Z',
        0,'cancelled','unpaid',2 FROM club.access WHERE actor='openplay';
    INSERT INTO club.game(tenant,venue,id,starts,court,coach,revision,roster)
    SELECT tenant,venue,id,starts,court,coach,3,
      '{"Phase":"cancelled","Terms":{"Fee":500},"Seats":[{"Id":"00000000-0000-0000-0000-000000000005",
      "Amount":500,"Actor":"player","State":"refund_requested"}]}' FROM club.entry WHERE customer='openplay';
    DO $$ DECLARE site record;
    BEGIN
        FOR site IN SELECT tenant,venue,id FROM club.game LOOP
            PERFORM set_config('club.tenant',site.tenant::text,true),set_config('club.venue',site.venue::text,true);
            INSERT INTO club.play_log(tenant,venue,actor,request_id,fingerprint,game_id,revision,action,seat_id,amount,provider)
            VALUES(site.tenant,site.venue,'player',gen_random_uuid(),decode(repeat('00',32),'hex'),site.id,2,'join',
                '00000000-0000-0000-0000-000000000005',500,'tbank');
        END LOOP;
    END $$;
    INSERT INTO club.game_refund(tenant,venue,game_id,seat_id,customer,amount,release_revision)
    SELECT tenant,venue,game_id,seat_id,actor,amount,3 FROM club.play_log;
    INSERT INTO club.play_log(tenant,venue,actor,request_id,fingerprint,game_id,revision,action,released)
    SELECT tenant,venue,'admin',gen_random_uuid(),decode(repeat('00',32),'hex'),id,3,'cancel',
        ARRAY['00000000-0000-0000-0000-000000000005'::uuid] FROM club.game;
    """;
await Run(init,paidSeatFixture);
await using (var c = await pool.OpenConnectionAsync())
{
    await using var tx = await c.BeginTransactionAsync();
    const string statements = " FROM club.seat_reconciliation(1,1,'2001-01-01 10:00Z','2001-01-01 11:00Z')";
    await Run(c,"SET LOCAL club.actor='finance'; SET LOCAL club.tenant='1'; SET LOCAL club.venue='1'");
    await Check(c,"SELECT count(*)::int" + statements,1);
    const string pageRead = "SELECT count(*)::int FROM club.finance_page(1,1,'2001-01-01 10:00Z','2001-01-01 11:00Z',0,0,true)";
    await Check(c,pageRead,1);
    await Check(c,pageRead.Replace("(1,1,", "(2,1,"),0);
    await Check(c,pageRead.Replace("(1,1,", "(1,2,"),0);
    await Run(c,"SET LOCAL club.actor='owner'");
    await Check(c,pageRead,0);
    await Run(c,"SET LOCAL club.actor='finance'");
    await Check(c,"SELECT matched AND reason IS NULL AND payment_state='requested' AND amount=500" + statements,true);
    await using (var swap = await init.BeginTransactionAsync())
    {
        await Run(init,"""
            SET LOCAL club.actor='finance'; SET LOCAL club.tenant='1'; SET LOCAL club.venue='1';
            UPDATE club.play_log SET request_id=gen_random_uuid() WHERE tenant=1 AND venue=1 AND action='join';
            """);
        await Check(init,"SELECT NOT matched AND reason='order_details'" + statements,true);
        await Run(init,"UPDATE club.game SET roster=roster-'Phase' WHERE tenant=1 AND venue=1");
        await Check(init,"SELECT NOT matched AND reason='game_phase'" + statements,true);
        await Run(init,"UPDATE club.game SET roster=roster-'Terms' WHERE tenant=1 AND venue=1");
        await Check(init,"SELECT NOT matched AND reason='seat_details'" + statements,true);
        await swap.RollbackAsync();
    }
    await Check(c,"SELECT count(*)::int" + statements.Replace("(1,1,", "(2,1,"),0);
    await Check(c,"SELECT count(*)::int" + statements.Replace("(1,1,", "(1,2,"),0);
    await Run(init,"UPDATE club.game_refund SET amount=499 WHERE tenant=1 AND venue=1");
    await Check(c,"SELECT NOT matched AND reason='seat_release'" + statements,true);
    await Run(init,"DELETE FROM club.game_refund WHERE tenant=1 AND venue=1");
    await Check(c,"SELECT NOT matched AND reason='seat_release'" + statements,true);
    await Run(init,"DELETE FROM club.play_log WHERE tenant=1 AND venue=1");
    await Check(c,"SELECT NOT matched AND reason='seat_log'" + statements,true);
    const string summary = " FROM club.review_totals(1,1,'2001-01-01 00:00 Asia/Novosibirsk','2001-01-02 00:00 Asia/Novosibirsk')";
    await Check(c,"SELECT count(*)::int" + summary,0);
    await Run(c,"SET LOCAL club.actor='owner'");
    await Check(c,"SELECT seats=1 AND bookings=0" + summary + " WHERE reason='seat_log'",true);
    string complete = summary.Replace("review_totals", "complete_review");
    await Check(c,"SELECT seats=1 AND bookings=0" + complete + " WHERE reason='seat_log'",true);
    await Check(c,"SELECT count(*)::int" + complete.Replace("(1,1,", "(2,1,"),0);
    await Check(c,"SELECT count(*)::int" + complete.Replace("(1,1,", "(1,2,"),0);
    await Check(c,"SELECT count(*)::int" + complete.Replace("00:00", "01:00"),0);
    await Check(c,"SELECT count(*)::int" + complete.Replace("01-02", "01-03"),0);
    string receipts = summary.Replace("review_totals", "owner_cash_review");
    await Check(c,"SELECT seats=1 AND bookings=0 AND documents IS NULL" + receipts + " WHERE reason='seat_log'",true);
    await Check(c,"SELECT count(*)::int" + receipts.Replace("(1,1,", "(2,1,"),0);
    await Check(c,"SELECT count(*)::int" + receipts.Replace("(1,1,", "(1,2,"),0);
    await Check(c,"SELECT count(*)::int" + receipts.Replace("00:00", "01:00"),0);
    await Check(c,"SELECT count(*)::int" + receipts.Replace("01-02", "01-03"),0);
    await Run(c,"SET LOCAL club.actor='finance'");
    await Check(c,"SELECT count(*)::int" + complete,0);
    await Check(c,"SELECT count(*)::int" + receipts,0);
    await Run(c,"SET LOCAL club.actor='owner'");
    await Check(c,"SELECT count(*)::int" + statements,0);
    await Run(c,"SET LOCAL club.actor='player'");
    await Check(c,"SELECT count(*)::int" + statements,0);
    await tx.RollbackAsync();
}
const string resetPayments = "DELETE FROM club.refund_event; DELETE FROM club.refund_part; DELETE FROM club.payment_issue; DELETE FROM club.payment_event; DELETE FROM club.payment_order; ";
const string clearSeats = resetPayments + """
    DELETE FROM club.game_refund; DELETE FROM club.play_log; DELETE FROM club.game;
    DELETE FROM club.entry WHERE customer='openplay';
    DELETE FROM club.access WHERE actor='openplay' AND (tenant<>1 OR venue<>1);
    """;
await Run(init,clearSeats);
await Probe(1,1,"admin",1);
await Probe(1,1,"owner",0,insert,"42501",report:true);
foreach (string actor in new[] {"finance","owner"})
    foreach (string helper in new[] {"booking_review_rows","seat_review_rows"})
        await Probe(1,1,actor,0,$"SELECT * FROM club.{helper}(1,1,'2001-01-01 00:00 Asia/Novosibirsk','2001-01-02 00:00 Asia/Novosibirsk')",
            "42501",report:true);
await Probe(1,1,"finance",0,"SELECT * FROM club.order_issues(1,1,'booking',gen_random_uuid(),gen_random_uuid())","42501",report:true);
await Probe(1,1,"finance",0,"SELECT * FROM club.payment_issue","42501",report:true);
await Probe(1,1,"finance",0,insert,"42501",report:true);
async Task VerifyReconciliation(string expected = "")
{
    await using var c = await pool.OpenConnectionAsync();
    await using var tx = await c.BeginTransactionAsync();
    await Run(c, "SET LOCAL club.actor='finance'; SET LOCAL club.tenant='1'; SET LOCAL club.venue='1'");
    const string source = " FROM club.reconciliation(1,1,'2001-01-01 09:00Z','2001-01-01 10:00Z')";
    await Check(c, "SELECT matched AND reason IS NULL OR NOT matched AND reason IS NOT NULL" + source,true);
    await Check(c, "SELECT coalesce(reason,'')" + source,expected);
    await tx.RollbackAsync();
}
await VerifyReconciliation();
// Corrupt the disposable fixture as its owner. A matching latest snapshot alone is insufficient.
await Run(init, """
    SET LOCAL club.tenant='1'; SET LOCAL club.venue='1';
    UPDATE club.entry SET payment='paid',provider='local',version=2 WHERE tenant=1 AND venue=1;
    INSERT INTO club.receipt(tenant,venue,actor,request_id,fingerprint,action,entry_id,version,snapshot)
    SELECT 1,1,'player',gen_random_uuid(),decode(repeat('00',32),'hex'),'pay',id,version,to_jsonb(e)
    FROM club.entry e WHERE tenant=1 AND venue=1;
    """);
await VerifyReconciliation();
// A provider receipt must identify the original command, even when every monetary field matches.
await using (var substitution = await init.BeginTransactionAsync())
{
    await Run(init,"SET LOCAL club.tenant='1'; SET LOCAL club.venue='1'; SET LOCAL club.actor='finance'; UPDATE club.receipt SET request_id=gen_random_uuid() WHERE action='pay'");
    await Check(init,"SELECT NOT matched AND reason='order_details' FROM club.reconciliation(1,1,'2001-01-01 09:00Z','2001-01-01 10:00Z')",true);
    await substitution.RollbackAsync();
}
await Run(init, """
    UPDATE club.receipt SET snapshot=jsonb_set(snapshot,'{price}','"bad"') WHERE version=2;
    """);
await VerifyReconciliation("latest_receipt");
await Run(init,"UPDATE club.receipt SET snapshot=jsonb_set(snapshot,'{price}','120000') WHERE version=2");
await VerifyReconciliation();
await Run(init, """
    UPDATE club.entry SET status='cancelled',version=3 WHERE tenant=1 AND venue=1;
    INSERT INTO club.receipt(tenant,venue,actor,request_id,fingerprint,action,entry_id,version,snapshot)
    SELECT 1,1,'player',gen_random_uuid(),decode(repeat('00',32),'hex'),'cancel',id,version,to_jsonb(e)
    FROM club.entry e WHERE tenant=1 AND venue=1;
    """);
await VerifyReconciliation("transition");
await Probe(2,1,"owner",0);
await Probe(1,2,"owner",0);
await Probe(2,1,"finance",0);
await Probe(1,2,"finance",0);
await Run(init,"UPDATE club.access SET archived=true WHERE actor IN ('finance','owner') AND tenant=1 AND venue=1");
await Probe(1,1,"finance",0);
await Probe(1,1,"owner",0,accessRevoked:true);
await Run(init,"UPDATE club.access SET archived=false WHERE actor IN ('finance','owner') AND tenant=1 AND venue=1");
await Probe(1,1,"finance",0,report:true);
await Probe(1,1,"owner",0,report:true);
await Run(init,"UPDATE club.access SET enabled=false WHERE actor IN ('finance','owner') AND tenant=1 AND venue=1");
await Probe(1,1,"finance",0);
await Probe(1,1,"owner",0,accessRevoked:true);
await Run(init,"UPDATE club.access SET enabled=false WHERE actor='player' AND tenant=1 AND venue=1");
await Probe(1,1,"player",0,insert,"42501");
await Run(init,resetPayments+"UPDATE club.access SET enabled=true WHERE actor<>'openplay'; DELETE FROM club.receipt; DELETE FROM club.entry WHERE starts='2001-01-01 09:00Z'");
await Probe(1,1,"player",0);
Console.WriteLine("Private PG18: roles, two clubs, branch, revoke and pooled connection after commit, rollback and error OK.");

// No background process runs during bootstrap. Simulate crashes on both sides of the inbox commit.
await ConfigureDispatch();
var worker = new NpgsqlConnectionStringBuilder(settings.ConnectionString)
    { Username="club_dispatch",Password=Required("CLUB_WORKER_PASSWORD"),MaxPoolSize=3 };
await using (var dispatch = NpgsqlDataSource.Create(worker.ConnectionString))
{
    var queue = new NoticeQueue(dispatch,1,1);
    var neighbor = new NoticeQueue(dispatch,2,1);
    var ct = CancellationToken.None;
    await Run(init,"""
        INSERT INTO club.outbox(tenant,venue,recipient,kind,starts,court)
        VALUES(1,1,'player','book',now(),1),(2,1,'guest','move',now(),1),(1,2,'player','cancel',now(),1);
        """);
    var claims = await Task.WhenAll(queue.Claim(ct),queue.Claim(ct));
    var lost = claims.SelectMany(x => x).Single();
    if ((await queue.Claim(ct)).Count!=0 || await neighbor.Deliver(lost,ct)!=0 || await neighbor.Fail(lost,ct)!=0)
        throw new InvalidOperationException("Competing or foreign lease");
    const string expire = "UPDATE club.outbox SET available_at=now()-interval '1 second' WHERE tenant=1 AND venue=1";
    await Run(init,expire);
    var reacquired = (await queue.Claim(ct)).Single();
    if (reacquired.Token==lost.Token || lost.Id!=reacquired.Id || await queue.Fail(lost,ct)!=0 ||
        await queue.Deliver(lost,ct)!=0 || await queue.Deliver(reacquired,ct)!=1)
        throw new InvalidOperationException("Stale delivery after lease turnover");
    await Run(init,expire);
    if ((await queue.Claim(ct)).Count!=0 || await queue.Deliver(reacquired,ct)!=0 ||
        await queue.Fail(reacquired,ct)!=0) throw new InvalidOperationException("Duplicate after lost ACK");
    await Check(init,"SELECT count(*)::int FROM club.outbox WHERE state='done' AND attempts=2 AND lease IS NULL",1);
    await Check(init,"SELECT count(*)::int FROM club.inbox",1);
    await Check(init,"SELECT count(*)::int FROM club.outbox WHERE state='ready' AND attempts=0",2);
    await using (var c = await pool.OpenConnectionAsync())
    {
        await using var tx = await c.BeginTransactionAsync();
        const string inbox = "SELECT count(*)::int FROM club.inbox";
        await Check(c,inbox,0);
        await Run(c,"SET LOCAL club.tenant='1';SET LOCAL club.venue='1';SET LOCAL club.actor='player'");
        await Check(c,inbox,1);
        await Run(c,"SET LOCAL club.actor='guest'");
        await Check(c,inbox,0);
        await Run(c,"SET LOCAL club.actor='player';SET LOCAL club.tenant='2'");
        await Check(c,inbox,0);
        await Run(c,"SET LOCAL club.tenant='1';SET LOCAL club.venue='2'");
        await Check(c,inbox,0);
        await Run(c,"SET LOCAL club.venue='1'");
        await Run(init,"UPDATE club.access SET enabled=false WHERE actor='player' AND tenant=1 AND venue=1");
        await Check(c,inbox,0);
        await Run(init,"UPDATE club.access SET enabled=true WHERE actor='player' AND tenant=1 AND venue=1");
        await tx.RollbackAsync();
    }
    await Run(init,"""
        INSERT INTO club.outbox(tenant,venue,recipient,kind,starts,court)
        VALUES(1,1,'guest','pay',now(),2);
        """);
    for (int i=0;i<4;i++)
    {
        var failed = (await queue.Claim(ct)).Single();
        if (await queue.Fail(failed,ct)!=1 || (await queue.Claim(ct)).Count!=0)
            throw new InvalidOperationException("Retry backoff lost");
        await Run(init,expire);
    }
    await Check(init,"SELECT count(*)::int FROM club.outbox WHERE state='dead' AND attempts=4",1);
    if ((await queue.Claim(ct)).Count!=0) throw new InvalidOperationException("Unbounded retries");
    var quiet = (await neighbor.Claim(ct)).Single();
    if (await neighbor.Deliver(quiet,ct)!=1 || await neighbor.Fail(quiet,ct)!=0)
        throw new InvalidOperationException("Neighbor unable to progress");
    await Run(init,"DELETE FROM club.inbox; DELETE FROM club.outbox");
    if (args.Length == 0 && Environment.GetEnvironmentVariable("CLUB_MODE") == "demo" &&
        Environment.GetEnvironmentVariable("CLUB_INSTALLATION") is null)
        await NoticeCommitProof.Run(init,dispatch,worker.ConnectionString);
    // Three identical amounts in separate scopes. A mismatching cancellation must remain pending.
    await Run(init,"""
        INSERT INTO club.entry(tenant,venue,id,customer,court,coach,starts,ends,price,status,payment,version,provider)
        SELECT tenant,venue,'402c1200-0000-4000-8000-000000000001'::uuid,'player',1,false,'2001-01-01 09:00Z','2001-01-01 10:00Z',
            120000,'cancelled','requested',3,'yookassa' FROM club.access WHERE actor='player';
        DO $$ DECLARE site record;
        BEGIN
            FOR site IN SELECT tenant,venue FROM club.access WHERE actor='player' LOOP
                PERFORM set_config('club.tenant',site.tenant::text,true),
                    set_config('club.venue',site.venue::text,true),set_config('club.actor','player',true);
                INSERT INTO club.receipt(tenant,venue,actor,request_id,fingerprint,action,entry_id,version,snapshot,recorded_at)
                SELECT tenant,venue,'player',gen_random_uuid(),decode(repeat('00',32),'hex'),x.action,id,x.v,
                    to_jsonb(e)||jsonb_build_object('payment',x.payment,'status',x.state,'version',x.v,
                        'provider',CASE WHEN x.v>1 THEN e.provider END),
                    now()-interval '10 seconds'
                FROM club.entry e CROSS JOIN (VALUES('book',1,'unpaid','confirmed'),('pay',2,'paid','confirmed'),
                    ('cancel',3,'requested','cancelled')) AS x(action,v,payment,state)
                WHERE e.tenant=site.tenant AND e.venue=site.venue;
            END LOOP;
        END $$;
        UPDATE club.receipt SET snapshot=jsonb_set(snapshot,'{price}','119999') WHERE tenant=1 AND venue=1 AND action='pay';
        """);
    await queue.SettleTestRefunds(ct);
    await Check(init,"SELECT count(*)::int FROM club.refund_ack",0);
    await VerifyReconciliation("payment_receipt");
    await Run(init,"UPDATE club.receipt SET snapshot=jsonb_set(snapshot,'{price}','120000') WHERE action='pay'");
    await VerifyReconciliation();
    // Identical ids in three scopes. Change one receipt at a time, keeping all other evidence intact.
    foreach (var action in new[] { "book", "pay", "cancel" })
    {
        await using var saved = new NpgsqlCommand("""
            SELECT snapshot::text FROM club.receipt WHERE tenant=1 AND venue=1 AND action=$1
            """,init);
        saved.Parameters.AddWithValue(action);
        if (await saved.ExecuteScalarAsync() is not string original) throw new InvalidOperationException("Missing receipt");
        string[] common = ["""{"customer":"guest"}""", """{"tenant":2}""", """{"venue":2}""", """{"number":-1}"""];
        string[] quote = ["""{"price":119999}""", """{"court":2}""", """{"coach":true}""", """{"payment":"paid"}""",
            """{"provider":"tbank"}""", """{"version":2}""", """{"pricing":null}""", """{"pricing":{"format":2}}"""];
        foreach (var patch in action=="book" ? common.Concat(quote) : common)
        {
            await using var mutate = new NpgsqlCommand("""
                UPDATE club.receipt SET snapshot=snapshot || $1::jsonb
                WHERE tenant=1 AND venue=1 AND action=$2
                """,init);
            mutate.Parameters.AddWithValue(patch);
            mutate.Parameters.AddWithValue(action);
            if (await mutate.ExecuteNonQueryAsync()!=1) throw new InvalidOperationException("Missing receipt");
            await VerifyReconciliation(action=="cancel" ? "latest_receipt" : "payment_receipt");
            await queue.SettleTestRefunds(ct);
            await Check(init,"SELECT NOT EXISTS(SELECT FROM club.refund_ack) AND NOT EXISTS(SELECT FROM club.refund_part)",true);
            await using var restore = new NpgsqlCommand("""
                UPDATE club.receipt SET snapshot=$1::jsonb WHERE tenant=1 AND venue=1 AND action=$2
                """,init);
            restore.Parameters.AddWithValue(original);
            restore.Parameters.AddWithValue(action);
            if (await restore.ExecuteNonQueryAsync()!=1) throw new InvalidOperationException("Lost receipt");
            await VerifyReconciliation();
        }
    }
    // Legacy evidence above had no split. Test the same booking with a server price envelope.
    await Run(init,"""
        UPDATE club.receipt SET snapshot=snapshot || jsonb_build_object('pricing',jsonb_build_object(
            'format',1,'tenant',tenant,'venue',venue,'entry',entry_id,'version',version,'tariffRevision',1,
            'amounts',jsonb_build_object('currency','RUB','total',120000,'court',120000,'coach',null)))
        WHERE tenant=1 AND venue=1 AND action='book'
        """);
    await VerifyReconciliation();
    foreach (var amounts in new[] {
        """{"court":119999,"coach":null}""", """{"court":119999,"coach":1}""",
        """{"court":"120000","coach":null}""", """{"court":120000,"coach":0}""",
        """{"court":120000}""", """{"court":120000,"coach":null,"total":120001}""" })
    {
        await using var mutate = new NpgsqlCommand("""
            UPDATE club.receipt SET snapshot=jsonb_set(snapshot,'{pricing,amounts}',
                jsonb_build_object('currency','RUB','total',120000)||$1::jsonb)
            WHERE tenant=1 AND venue=1 AND action='book'
            """,init);
        mutate.Parameters.AddWithValue(amounts);
        if (await mutate.ExecuteNonQueryAsync()!=1) throw new InvalidOperationException("Missing price");
        await VerifyReconciliation("payment_receipt");
        await queue.SettleTestRefunds(ct);
        await Check(init,"SELECT NOT EXISTS(SELECT FROM club.refund_ack) AND NOT EXISTS(SELECT FROM club.refund_part)",true);
    }
    await Run(init,"""
        UPDATE club.receipt SET snapshot=jsonb_set(snapshot,'{pricing,amounts}',
            jsonb_build_object('currency','RUB','total',120000,'court',120000,'coach',null))
        WHERE tenant=1 AND venue=1 AND action='book'
        """);
    await VerifyReconciliation();
    Console.WriteLine("Payment origin: quote, actor, scope, paid version, amounts, legacy and refund guard OK.");
    // A chain with a gap must not settle, even if its payment and cancellation are intact.
    await Run(init,"UPDATE club.receipt SET version=4 WHERE tenant=1 AND venue=1 AND action='book'");
    await VerifyReconciliation("receipt_history");
    await queue.SettleTestRefunds(ct);
    await Check(init,"SELECT count(*)::int FROM club.refund_ack",0);
    await Run(init,"UPDATE club.receipt SET version=1 WHERE tenant=1 AND venue=1 AND action='book'");
    await VerifyReconciliation();
    // Each mutation is committed so the worker and reporting connection see exactly the same change.
    foreach (var field in new[] { "currency='USD'", "provider='tbank'", "merchant='club-1-2'",
                 "provider_payment=gen_random_uuid()", "amount=119999" })
    {
        await Run(init,$"UPDATE club.payment_event SET {field} WHERE tenant=1 AND venue=1");
        await VerifyReconciliation("payment_evidence");
        await queue.SettleTestRefunds(ct);
        await Check(init,"SELECT NOT EXISTS(SELECT FROM club.refund_ack) AND NOT EXISTS(SELECT FROM club.refund_part)",true);
        await Run(init,"""
            UPDATE club.payment_event ev SET (currency,provider,merchant,provider_payment,amount)=
                (o.currency,o.provider,o.merchant,o.provider_payment,o.amount)
            FROM club.payment_order o WHERE (ev.tenant,ev.venue,ev.order_id)=(o.tenant,o.venue,o.id)
              AND ev.tenant=1 AND ev.venue=1
            """);
        await VerifyReconciliation();
    }
    // A concurrent reservation may hold the order. The worker must leave this item for a later pass.
    await using (var locked = await init.BeginTransactionAsync())
    {
        await Run(init,"SELECT FROM club.payment_order WHERE tenant=1 AND venue=1 FOR UPDATE");
        await queue.SettleTestRefunds(ct);
        await Check(init,"SELECT count(*)::int FROM club.refund_ack",0);
        await locked.RollbackAsync();
    }
    await Task.WhenAll(queue.SettleTestRefunds(ct),queue.SettleTestRefunds(ct));
    await Check(init,"SELECT count(*)::int FROM club.refund_ack",1);
    await Check(init,"SELECT tenant=1 AND venue=1 AND amount=120000 AND provider='yookassa' FROM club.refund_ack",true);
    await VerifyReconciliation();
    await using (var read = await pool.OpenConnectionAsync())
    {
        await using var tx = await read.BeginTransactionAsync();
        const string visible = "SELECT count(*)::int FROM club.refund_ack";
        await Run(read,"SET LOCAL club.tenant='1';SET LOCAL club.venue='1';SET LOCAL club.actor='player'");
        await Check(read,visible,1);
        await Run(read,"SET LOCAL club.actor='guest'");
        await Check(read,visible,0);
        await Run(read,"SET LOCAL club.actor='player';SET LOCAL club.tenant='2'");
        await Check(read,visible,0);
        await Run(read,"SET LOCAL club.tenant='1';SET LOCAL club.venue='2'");
        await Check(read,visible,0);
        await tx.RollbackAsync();
    }
    await Check(init,"SELECT count(*)=1 AND bool_and(amount=120000 AND state='confirmed') FROM club.refund_part",true);
    await Run(init,"UPDATE club.refund_event SET amount=119999");
    await VerifyReconciliation("payment_evidence");
    await Run(init,"UPDATE club.refund_event SET amount=120000");
    await VerifyReconciliation();
    await using (var missing = await init.BeginTransactionAsync())
    {
        await Run(init,"SET LOCAL club.actor='finance'; SET LOCAL club.tenant='1'; SET LOCAL club.venue='1'; DELETE FROM club.refund_ack");
        await Check(init,"SELECT NOT matched AND reason='refund_balance' FROM club.reconciliation(1,1,'2001-01-01 09:00Z','2001-01-01 10:00Z')",true);
        await missing.RollbackAsync();
    }
    await Run(init,"UPDATE club.refund_ack SET amount=119999");
    await VerifyReconciliation("refund_ack");
    await Run(init,resetPayments+"DELETE FROM club.refund_ack; DELETE FROM club.receipt; DELETE FROM club.entry; DELETE FROM club.outbox");
    Console.WriteLine("Local refund: payment amount, two clubs, branch isolation, concurrent ACK and discrepancy OK.");
    await Run(init,paidSeatFixture);
    await Run(init,"DELETE FROM club.play_log WHERE action='cancel'; UPDATE club.game_refund SET requested_at=now()-interval '30 seconds'");
    const string countSeatAck = "SELECT count(*)::int FROM club.game_refund_ack";
    await queue.SettleTestRefunds(ct);
    await Check(init,countSeatAck,0); // No decision in the log yet.
    await Run(init,"""
        INSERT INTO club.play_log(tenant,venue,actor,request_id,fingerprint,game_id,revision,action,released)
        SELECT tenant,venue,'admin',gen_random_uuid(),decode(repeat('00',32),'hex'),id,3,'cancel',
            ARRAY['00000000-0000-0000-0000-000000000005'::uuid] FROM club.game;
        UPDATE club.game_refund SET customer='guest' WHERE tenant=1 AND venue=1;
        """);
    await queue.SettleTestRefunds(ct);
    await Check(init,countSeatAck,0);
    await Run(init,"UPDATE club.game_refund SET customer='player',amount=501 WHERE tenant=1 AND venue=1");
    await queue.SettleTestRefunds(ct);
    await Check(init,countSeatAck,0);
    await Run(init,"UPDATE club.game_refund SET amount=500,release_revision=2 WHERE tenant=1 AND venue=1");
    await queue.SettleTestRefunds(ct);
    await Check(init,countSeatAck,0);
    // Two legitimate departures by the same participant. A later exit must not settle the earlier seat.
    await Run(init,"""
        SET LOCAL club.actor='admin'; SET LOCAL club.tenant='1'; SET LOCAL club.venue='1';
        UPDATE club.game SET revision=6 WHERE tenant=1 AND venue=1;
        INSERT INTO club.play_log(tenant,venue,actor,request_id,fingerprint,game_id,revision,action,seat_id,amount,provider)
        SELECT tenant,venue,'player',gen_random_uuid(),decode(repeat('00',32),'hex'),id,4,'join',
            '00000000-0000-0000-0000-000000000006',500,'tbank' FROM club.game WHERE tenant=1 AND venue=1;
        UPDATE club.game SET roster=jsonb_insert(roster,'{Seats,1}',
          '{"Id":"00000000-0000-0000-0000-000000000006","Amount":500,"Actor":"player","State":"refund_requested"}')
          WHERE tenant=1 AND venue=1;
        UPDATE club.play_log SET actor='player',action='leave' WHERE tenant=1 AND venue=1 AND revision=3;
        INSERT INTO club.play_log(tenant,venue,actor,request_id,fingerprint,game_id,revision,action,released)
        SELECT tenant,venue,'player',gen_random_uuid(),decode(repeat('00',32),'hex'),id,5,'leave',
            ARRAY['00000000-0000-0000-0000-000000000006'::uuid]
          FROM club.game WHERE tenant=1 AND venue=1;
        UPDATE club.game_refund SET release_revision=5 WHERE tenant=1 AND venue=1;
        """);
    await queue.SettleTestRefunds(ct);
    await Check(init,countSeatAck,0);
    await Run(init,"""
        DELETE FROM club.play_log WHERE revision IN (4,5);
        UPDATE club.play_log SET actor='admin',action='cancel' WHERE tenant=1 AND venue=1 AND revision=3;
        UPDATE club.game SET revision=3,roster=roster #- '{Seats,1}' WHERE tenant=1 AND venue=1;
        """);
    await Run(init,"UPDATE club.game_refund SET release_revision=3 WHERE tenant=1 AND venue=1");
    await Task.WhenAll(queue.SettleTestRefunds(ct),queue.SettleTestRefunds(ct));
    await queue.SettleTestRefunds(ct);
    await Check(init,countSeatAck,1);
    await Check(init,"SELECT tenant=1 AND venue=1 AND amount=500 AND customer='player' AND currency='RUB' AND provider='tbank' FROM club.game_refund_ack",true);
    await Check(init,"SELECT count(*)=1 AND bool_and(provider='tbank' AND amount=500 AND outcome='confirmed') FROM club.refund_event",true);
    await using (var read = new NpgsqlConnection(games.ConnectionString))
    {
        await read.OpenAsync();
        await Check(read,countSeatAck,0);
        await Run(read,"SET club.tenant='1';SET club.venue='1';SET club.actor='player'");
        await Check(read,countSeatAck,1);
        await Run(read,"SET club.actor='guest'");
        await Check(read,countSeatAck,0);
        await Run(read,"SET club.actor='admin'");
        await Check(read,countSeatAck,1);
        await Check(read,"SELECT NOT has_table_privilege('club.game_refund_ack','INSERT') AND NOT has_function_privilege('club.simulate_refunds(int,int)','EXECUTE')",true);
        await Run(read,"SET club.tenant='2'");
        await Check(read,countSeatAck,0);
        await Run(read,"SET club.tenant='1';SET club.venue='2'");
        await Check(read,countSeatAck,0);
    }
    await using (var read = await pool.OpenConnectionAsync())
    {
        await using var tx = await read.BeginTransactionAsync();
        await Run(read,"SET LOCAL club.actor='finance'; SET LOCAL club.tenant='1'; SET LOCAL club.venue='1'");
        const string paid = " FROM club.seat_reconciliation(1,1,'2001-01-01 10:00Z','2001-01-01 11:00Z')";
        await Check(read,"SELECT matched AND payment_state='refunded' AND amount=500" + paid,true);
        await Run(init,"UPDATE club.play_log SET amount=499 WHERE action='join' AND tenant=1 AND venue=1");
        await Check(read,"SELECT NOT matched AND reason='seat_details' AND payment_state<>'refunded'" + paid,true);
        await tx.RollbackAsync();
    }
    await Check(init,"SELECT count(*)::int FROM club.outbox WHERE kind='refund_requested' AND tenant=1 AND venue=1",1);
    await Run(init,"DELETE FROM club.outbox WHERE kind='refund_requested' AND tenant=1 AND venue=1; DELETE FROM club.game_refund_ack;" + clearSeats);
    Console.WriteLine("Seat refunds: cancellation log, actor, amount, version, competing workers, finance and scope OK.");
}
await Probe(1,1,"admin",0,"INSERT INTO club.game_refund_ack DEFAULT VALUES","42501");
await Probe(1,1,"player",0,"SELECT * FROM club.outbox","42501");
await Probe(1,1,"admin",0,"SELECT club.simulate_refunds(1,1)","42501");
await Probe(1,1,"finance",0,"SELECT club.simulate_refunds(1,1)","42501");
await Probe(1,1,"player",0,"INSERT INTO club.refund_ack DEFAULT VALUES","42501");
await Probe(1,1,"player",0,insert + """
    INSERT INTO club.receipt(tenant,venue,actor,request_id,fingerprint,action,entry_id,version,snapshot)
    SELECT 1,1,'player',gen_random_uuid(),decode(repeat('00',32),'hex'),'book',id,version,to_jsonb(e)
    FROM club.entry e;
    """);
await Check(init,"SELECT count(*)::int FROM club.outbox",0);
Console.WriteLine("Local outbox: isolation, rollback, competing claims, lease loss, deduplication and dead letters OK.");

await Probe(1,1,"owner",0,"SELECT * FROM club.payment_order","42501");
await Probe(1,1,"player",0,"INSERT INTO club.payment_event DEFAULT VALUES","42501");
await Probe(1,1,"finance",0,"SELECT * FROM club.payment_issue","42501");
await Probe(1,1,"admin",0,"SELECT club.record_payment(1,1,'local','training','club-1-1',gen_random_uuid(),gen_random_uuid(),gen_random_uuid(),100,'RUB','confirmed')","42501");
await Probe(1,1,"owner",0,"SELECT * FROM club.refund_part","42501");
await Probe(1,1,"finance",0,"SELECT club.reserve_refund(1,1,gen_random_uuid(),gen_random_uuid(),1)","42501");
await Probe(1,1,"owner",0,"SELECT club.refund_ledger_ok(1,1,gen_random_uuid(),NULL)","42501");
await Probe(1,1,"admin",0,"INSERT INTO club.refund_event DEFAULT VALUES","42501");
await PaymentProof.Run(init,bootstrapSettings);

// Same event IDs in three scopes. Lose the simulator process between send and confirmation.
await Probe(1,1,"owner",0,"SELECT club.simulate_channels(1,1)","42501");
await Probe(1,1,"player",0,"SELECT club.resolve_channel(1,1,gen_random_uuid(),'telegram','failed')","42501");
await Probe(1,1,"admin",0,"UPDATE club.delivery SET resolution='failed'","42501");
await Run(init,"""
    INSERT INTO club.channel_plan(tenant,venue,actor,revision,request_id,card_version,telegram,max_mode,preferred)
    SELECT tenant,venue,actor,2,gen_random_uuid(),1,
      CASE actor WHEN 'owner' THEN 'unknown' ELSE 'allow' END,
      CASE actor WHEN 'owner' THEN 'delivered' ELSE 'allow' END,'telegram'
    FROM club.access WHERE actor IN ('player','owner','guest');
    DO $$ DECLARE site record;
    BEGIN
        FOR site IN SELECT DISTINCT tenant,venue FROM club.access LOOP
            PERFORM set_config('club.tenant',site.tenant::text,true),set_config('club.venue',site.venue::text,true);
            INSERT INTO club.outbox(tenant,venue,id,recipient,kind,starts,court)
            SELECT tenant,venue,CASE WHEN actor='player' THEN '10000000-0000-0000-0000-000000000001'::uuid
                     ELSE '10000000-0000-0000-0000-000000000002'::uuid END, actor,'book',clock_timestamp(),1
            FROM club.access WHERE tenant=site.tenant AND venue=site.venue AND actor IN ('player','guest');
        END LOOP;
    END $$;
    INSERT INTO club.inbox(tenant,venue,id,recipient,kind,starts,court,created)
    SELECT tenant,venue,id,recipient,kind,starts,court,created FROM club.outbox;
    """);
const string deliveryCount = "SELECT count(*)::int FROM club.delivery";
await using (var dispatch = NpgsqlDataSource.Create(worker.ConnectionString))
{
    var routed = await Task.WhenAll(Enumerable.Range(0,8).Select(_ =>
        new NoticeQueue(dispatch,1,1).RouteMessages(CancellationToken.None)));
    if (routed.Sum() != 2) throw new InvalidOperationException("Duplicate message");
}
await Check(init,deliveryCount,2);
await Check(init,deliveryCount+" WHERE tenant=1 AND venue=1 AND outcome='unknown' AND channel='telegram'",2);
await using (var dispatch = NpgsqlDataSource.Create(worker.ConnectionString))
{
    var queue = new NoticeQueue(dispatch,1,1);
    var ct = CancellationToken.None;
    if (await queue.RouteMessages(ct)!=0) throw new InvalidOperationException("Retry after ambiguous delivery");
    await Run(init,"""
        -- Revoke and re-grant before the late refusal. Both writes share the original event's clock tick.
        INSERT INTO club.channel_plan(tenant,venue,actor,revision,request_id,card_version,telegram,max_mode,preferred,recorded_at)
        SELECT tenant,venue,recipient,v,gen_random_uuid(),1,'allow',mode,'telegram',created
        FROM club.outbox CROSS JOIN (VALUES (3,'off'),(4,'allow')) AS p(v,mode)
        WHERE tenant=1 AND venue=1 AND recipient='guest';
        """);
    await using var callback = await dispatch.OpenConnectionAsync(ct);
    await Run(callback,"SET club.tenant='1';SET club.venue='1'");
    const string decline = "SELECT club.resolve_channel(1,1,'10000000-0000-0000-0000-000000000001','telegram','failed')";
    await Check(callback,"SELECT club.simulate_channels(2,1)",0);
    await Check(callback,decline.Replace("1,1,","1,2,"),false);
    await Check(callback,decline.Replace("telegram","max"),false);
    await Check(callback,decline,true);
    await Check(callback,decline,false);
    await Check(callback,decline.Replace("failed","delivered"),false);
    await Check(callback,decline.Replace("00001'","00002'"),true);
    await Task.WhenAll(queue.RouteMessages(ct),queue.RouteMessages(ct));
    await Check(init,deliveryCount+" WHERE attempt=2 AND channel='max' AND outcome='delivered' AND event_id::text LIKE '%1'",1);
    await Check(init,deliveryCount+" WHERE attempt=2 AND channel='none' AND outcome='skipped' AND event_id::text LIKE '%2'",1);
    await Check(init,deliveryCount,4);
    await Task.WhenAll(new NoticeQueue(dispatch,1,2).RouteMessages(ct),new NoticeQueue(dispatch,2,1).RouteMessages(ct));
    await Check(init,deliveryCount,8);
    await Check(init,deliveryCount+" WHERE outcome='unknown' AND resolution IS NULL",4);
}
await using (var reader = await pool.OpenConnectionAsync())
await using (var tx = await reader.BeginTransactionAsync())
{
    await Run(reader,"SET LOCAL club.tenant='1'; SET LOCAL club.venue='1'; SET LOCAL club.actor='player'");
    await Check(reader,deliveryCount,2);
    await Check(reader,deliveryCount+" WHERE channel='max'",1);
    await Run(reader,"SET LOCAL club.actor='guest'");
    await Check(reader,deliveryCount+" WHERE channel='max'",0);
    await Run(reader,"SET LOCAL club.venue='2'");
    await Check(reader,deliveryCount,1);
    await Run(reader,"SET LOCAL club.actor='owner'");
    await Check(reader,deliveryCount,0);
    await tx.RollbackAsync();
}
// In the other branch keep the original revocation test. In the other club, change the
// owner policy before a delayed inbox copy and compare with a fresh event in the same tick.
await Run(init,"""
    INSERT INTO club.channel_plan(tenant,venue,actor,revision,request_id,card_version,telegram,max_mode,preferred)
    VALUES(1,2,'player',3,gen_random_uuid(),1,'allow','off','telegram');
    SET LOCAL club.tenant='2'; SET LOCAL club.venue='1';
    INSERT INTO club.outbox(tenant,venue,id,recipient,kind,starts,court,created)
    VALUES(2,1,'20000000-0000-0000-0000-000000000003','guest','book',now(),1,now());
    INSERT INTO club.channel_plan(tenant,venue,actor,revision,request_id,card_version,telegram,max_mode,preferred,recorded_at)
    VALUES(2,1,'owner',3,gen_random_uuid(),1,'off','off','telegram',now()),
          (2,1,'owner',4,gen_random_uuid(),1,'delivered','delivered','telegram',now());
    INSERT INTO club.outbox(tenant,venue,id,recipient,kind,starts,court,created)
    VALUES(2,1,'20000000-0000-0000-0000-000000000004','guest','book',now(),1,now());
    INSERT INTO club.inbox(tenant,venue,id,recipient,kind,starts,court,created)
    SELECT tenant,venue,id,recipient,kind,starts,court,created FROM club.outbox
    WHERE tenant=2 AND venue=1 AND id::text LIKE '20000000-%';
    """);
await using (var dispatch = NpgsqlDataSource.Create(worker.ConnectionString))
await using (var callback = await dispatch.OpenConnectionAsync())
{
    await Run(callback,"SET club.tenant='1';SET club.venue='2'");
    await Check(callback,"SELECT club.resolve_channel(1,2,'10000000-0000-0000-0000-000000000001','telegram','failed')",true);
    await Check(callback,"SELECT club.simulate_channels(1,2)",1);
    await Check(init,deliveryCount+" WHERE tenant=1 AND venue=2 AND attempt=2 AND outcome='skipped'",1);
    await Run(callback,"SET club.tenant='2';SET club.venue='1'");
    await Check(callback,"SELECT club.simulate_channels(2,1)",2);
    await Check(init,deliveryCount+" WHERE tenant=2 AND venue=1 AND event_id::text LIKE '%3' AND outcome='skipped'",1);
    await Check(init,deliveryCount+" WHERE tenant=2 AND venue=1 AND event_id::text LIKE '%4' AND channel='telegram' AND outcome='delivered'",1);
    await Check(callback,"SELECT club.simulate_channels(2,1)",0);
}
await Run(init,"DELETE FROM club.delivery; DELETE FROM club.inbox; DELETE FROM club.outbox; DELETE FROM club.channel_plan WHERE revision>1");
Console.WriteLine("Channels: process restart, duplicate callbacks, revoked fallback, same-tick plan changes, eight workers, isolation OK.");

static async Task BindStaff(NpgsqlConnection c, Guid session)
{
    await using var q=new NpgsqlCommand("SELECT set_config('club.tariff_session',$1,true)",c);
    q.Parameters.AddWithValue(session.ToString("D"));
    await q.ExecuteNonQueryAsync();
}

// Issue the two disposable staff assignments only after the earlier archive/disable tests.
var ownerSession=Guid.ParseExact(Environment.GetEnvironmentVariable("CLUB_OWNER_SESSION")!,"N");
var adminSession=Guid.ParseExact(Environment.GetEnvironmentVariable("CLUB_ADMIN_SESSION")!,"N");
foreach(var (actor,session) in new[]{("owner",ownerSession),("admin",adminSession)})
{
    await using var q=new NpgsqlCommand("""
        INSERT INTO club.tariff_session(session_id,tenant,venue,actor,expires_at,may_edit)
        VALUES($1,1,1,$2,clock_timestamp()+interval '1 day',true)
        """,init);
    q.Parameters.AddWithValue(session);
    q.Parameters.AddWithValue(actor);
    if(await q.ExecuteNonQueryAsync()!=1) throw new InvalidOperationException("Missing staff fixture.");
}

// The same runtime connection must not leak a price sheet or its history across memberships.
const string tariffInsert = """
    INSERT INTO club.tariff_log(tenant,venue,revision,actor,request_id,fingerprint,action,admin_edit,same_day,rules)
    VALUES(1,1,2,club.actor(),gen_random_uuid(),decode(repeat('00',32),'hex'),'policy',true,true,'[]')
    """;
await Probe(1,1,"owner",0,tariffInsert,"42501");
await Probe(1,1,"owner",0,tariffInsert,"42501",staff:adminSession);
await Probe(1,1,"owner",0,tariffInsert,staff:ownerSession);
await Probe(1,1,"admin",0,tariffInsert,"42501",staff:adminSession);
await Probe(1,1,"owner",0,"SELECT * FROM club.tariff_session","42501");
await Probe(1,1,"owner",0,"UPDATE club.tariff_session SET may_edit=true","42501");
await Probe(1,1,"admin",0,tariffInsert,"42501");
await Probe(1,1,"player",0,tariffInsert,"42501");
await Probe(1,2,"owner",0,tariffInsert,"42501");
await Probe(2,1,"owner",0,tariffInsert,"42501");
await Probe(1,1,"owner",0,"DELETE FROM club.tariff_log","42501");
await Probe(1,1,"owner",0,"UPDATE club.tariff_log SET admin_edit=true","42501");
await using (var rates = await pool.OpenConnectionAsync())
{
    await using var tx = await rates.BeginTransactionAsync();
    await Check(rates,"SELECT count(*)::int FROM club.tariff_sheet(1,1)",0);
    await Run(rates,"SET LOCAL club.tenant='1';SET LOCAL club.venue='1';SET LOCAL club.actor='owner'");
    await Check(rates,"SELECT count(*)::int FROM club.tariff_log",0);
    await Check(rates,"SELECT club.tariff_permitted(1,1,2,'policy',true,true) IS NULL",true);
    await BindStaff(rates,ownerSession);
    await Check(rates,"SELECT club.tariff_permitted(1,1,2,'policy',true,true)",true);
    await Run(rates,tariffInsert);
    await Check(rates,"SELECT rev FROM club.tariff_sheet(1,1)",2);
    await Run(rates,"SET LOCAL club.actor='player'");
    await Check(rates,"SELECT count(*)::int FROM club.tariff_log",0);
    await Check(rates,"SELECT rev FROM club.tariff_sheet(1,1)",2);
    foreach (var (tenant,venue) in new[] { (1,2),(2,1) })
    {
        await Run(rates,$"SET LOCAL club.tenant='{tenant}';SET LOCAL club.venue='{venue}'");
        await Check(rates,"SELECT count(*)::int FROM club.tariff_sheet(1,1)",0);
        await Check(rates,$"SELECT rev FROM club.tariff_sheet({tenant},{venue})",1);
    }
    await tx.RollbackAsync();
}
Console.WriteLine("Tariff isolation: scope, runtime role, immutable history, player projection, rollback OK.");

await PaymentPairProof.Run(init);

// Feed only synthetic route metadata to the private test controller. The
// runtime and the browser never receive an account lookup endpoint.
if (args is ["--recovery-fixture"] or ["--recovery-fixture","--temporary-installation"])
{
    // Only at creation. The --resume path has no directory export or new grants.
    bool restart = Environment.GetEnvironmentVariable("CLUB_INSTALLATION") is not null;
    if (restart != (args.Length==2) || !Console.IsOutputRedirected || Required("CLUB_FORMAT")!="local-club/5")
        throw new InvalidOperationException("Expected an isolated channel check.");
    await using var q=new NpgsqlCommand("""
        SELECT s.tenant_id,i.provider,i.installation_id,a.staff_id,a.simulated_user,
            CASE i.provider WHEN 'Max' THEN a.simulated_max ELSE a.simulated_telegram END,a.actor,a.account_id
        FROM club.d2_site s JOIN club.d2_account a USING(tenant,venue)
        JOIN migo_channel.installation i USING(tenant_id)
        WHERE s.tenant=1 AND s.venue=1 AND a.staff_id>0
        ORDER BY i.provider,a.staff_id LIMIT 21
        """,init);
    await using var reader=await q.ExecuteReaderAsync();
    var profiles=new List<object>();
    while (await reader.ReadAsync())
        profiles.Add(new { tenant=reader.GetGuid(0),provider=reader.GetString(1),installation=reader.GetGuid(2),
            person=reader.GetInt32(3),user=reader.GetInt64(4),subject=reader.GetGuid(5),
            actor=reader.GetString(6),account=reader.GetGuid(7) });
    if (profiles.Count is not (10 or 20)) throw new InvalidOperationException("Unexpected staff fixture.");
    Console.WriteLine("Recovery fixture "+JsonSerializer.Serialize(profiles));
}

if (args is ["--report-limit"])
{
    using var seed = new StreamReader(Assembly.GetExecutingAssembly().GetManifestResourceStream("report-limit.sql")!);
    await Run(init,await seed.ReadToEndAsync());
}

static async Task InstallInbox(NpgsqlConnection connection)
{
    foreach (var name in new[] { "notices.sql", "channels.sql", "inbox-match.sql" })
    {
        using var resource = new StreamReader(Assembly.GetExecutingAssembly().GetManifestResourceStream(name)!);
        await Run(connection,await resource.ReadToEndAsync());
    }
}
