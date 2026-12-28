using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using Npgsql;

namespace MiGO.Schedule.ReadProbe;

// Separate, opt-in Windows fixture. No connection string, external DB or port accepted.
// The Linux StandSocket contract and the EF migrator remain unchanged.
internal static partial class BusyCourtProof
{
    private static readonly string[] Readers = ["migo_busy_a1", "migo_busy_a2", "migo_busy_b", "migo_busy_short"];
    private const string Fixture = "tests/stand-busy-observer/";
    private static string stage = "start";
    private static string Secret() => Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
    private sealed class CheckFailure(string label) : Exception(label);
    private static void Check(bool value, string what)
    {
        if (!value) throw new CheckFailure(what);
    }

    private static async Task Tool(string file, params string[] args)
    {
        var config = new ProcessStartInfo(file) { UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardOutput = file != "pg_ctl", RedirectStandardError = file != "pg_ctl" };
        foreach (var key in config.Environment.Keys.Where(k => k.StartsWith("PG", StringComparison.OrdinalIgnoreCase)).ToArray())
            config.Environment.Remove(key);
        foreach (var arg in args) config.ArgumentList.Add(arg);
        using var child = Process.Start(config) ?? throw new InvalidOperationException("PG tool startup");
        // pg_ctl starts a long-lived child. Do not wait for EOF on inherited pipes.
        var output = file == "pg_ctl" ? Task.FromResult("") : child.StandardOutput.ReadToEndAsync();
        var error = file == "pg_ctl" ? Task.FromResult("") : child.StandardError.ReadToEndAsync();
        await child.WaitForExitAsync();
        await Task.WhenAll(output, error);
        Check(child.ExitCode == 0, file);
        if (file == "postgres") Check(output.Result.StartsWith("postgres (PostgreSQL) 18."), "PG18 required");
    }

    internal static async Task<int> RunAsync()
    {
        if (!OperatingSystem.IsWindows() || !File.Exists(Fixture + "observe.sql")) return 2;
        try
        {
            await Tool("postgres", "--version");
            using var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            int port = ((IPEndPoint)listener.LocalEndpoint).Port;
            listener.Stop();
            var directory = Directory.CreateTempSubdirectory("migo-busy-");
            var data = Path.Combine(directory.FullName, "pg");
            var auth = Path.Combine(directory.FullName, "bootstrap-auth");
            var log = Path.Combine(directory.FullName, "postgres.log");
            var run = Guid.NewGuid().ToString("N");
            var secret = Secret();
            try
            {
                stage = "initdb";
                await File.WriteAllTextAsync(auth, secret + "\n");
                try
                {
                    await Tool("initdb", "-D", data, "-U", "migo_bootstrap", "--pwfile", auth,
                        "--auth=scram-sha-256", "--no-locale", "-E", "UTF8", "--no-sync");
                }
                finally { File.Delete(auth); }
                // A failed readiness check may still leave a local postmaster running.
                try
                {
                    stage = "pg_ctl start";
                    await Tool("pg_ctl", "-D", data, "-s", "-w", "-t", "20", "-l", log, "-o",
                        $"-h 127.0.0.1 -p {port} -c migo.stand_run={run} -c log_statement=none -c log_min_error_statement=panic", "start");
                    await ExerciseAsync(port, run, secret, data);
                }
                finally
                {
                    var pid = Path.Combine(data, "postmaster.pid");
                    if (File.Exists(pid))
                    {
                        var lines = await File.ReadAllLinesAsync(pid);
                        Check(lines.Length >= 2 && string.Equals(Path.GetFullPath(lines[1]), data,
                            StringComparison.OrdinalIgnoreCase), "unexpected cluster directory");
                        await Tool("pg_ctl", "-D", data, "-m", "fast", "-s", "-w", "-t", "20", "stop");
                    }
                }
            }
            finally
            {
                // Refuse to remove anything if shutdown has not been confirmed.
                if (!File.Exists(Path.Combine(data, "postmaster.pid"))) directory.Delete(recursive: true);
            }
            Check(!Directory.Exists(directory.FullName), "temporary directory");
            Console.WriteLine("Busy court: closed");
            return 0;
        }
        catch (Exception e)
        {
            // Diagnostics never include a command, connection string, result or server message.
            var detail = e is PostgresException pg ? $"{pg.SqlState}/{pg.Position}" : e is CheckFailure ? e.Message : e.GetType().Name;
            Console.Error.WriteLine($"Busy court failed at {stage} ({detail})");
            return 1;
        }
    }

    private static async Task ExerciseAsync(int port, string run, string secret, string data)
    {
        using var budget = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        var ct = budget.Token;
        async Task<NpgsqlConnection> Open(string role, string password, string database = "migo_stand")
        {
            var c = new NpgsqlConnection(new NpgsqlConnectionStringBuilder
            {
                Host = "127.0.0.1", Port = port, Database = database, Username = role, Password = password,
                Pooling = false, SslMode = SslMode.Disable, Timeout = 3, CommandTimeout = 5, IncludeErrorDetail = false
            }.ConnectionString);
            try
            {
                await c.OpenAsync(ct);
                await using var q = new NpgsqlCommand("""
                    SELECT current_setting('migo.stand_run',true)=@run AND session_user=@role AND current_user=session_user
                      AND current_database()=@db AND current_setting('server_version_num')::int/10000=18
                      AND inet_server_addr()='127.0.0.1'::inet AND inet_client_addr()='127.0.0.1'::inet
                      AND current_setting('listen_addresses')='127.0.0.1'
                    """, c);
                q.Parameters.AddWithValue("run", run);
                q.Parameters.AddWithValue("role", role);
                q.Parameters.AddWithValue("db", database);
                Check(await q.ExecuteScalarAsync(ct) is true, "cluster identity");
                return c;
            }
            catch { await c.DisposeAsync(); throw; }
        }

        stage = "isolated bootstrap";
        await using (var boot = await Open("migo_bootstrap", secret, "postgres"))
        {
            var location = await Scalar<string>(boot, "SHOW data_directory", ct);
            Check(string.Equals(Path.GetFullPath(location), data, StringComparison.OrdinalIgnoreCase), "temporary cluster");
            await Exec(boot, "CREATE ROLE migo_owner NOLOGIN; CREATE ROLE migo_api NOLOGIN NOINHERIT", ct);
            await Exec(boot, "CREATE DATABASE migo_stand OWNER migo_owner", ct);
            await Exec(boot, "REVOKE ALL ON DATABASE postgres,template1,migo_stand FROM PUBLIC", ct);
        }

        await using var owner = await Open("migo_bootstrap", secret);
        await using var observer = await Open("migo_bootstrap", secret);
        await SetupAsync(owner, ct);
        await VerifyAsync(owner, ct);
        stage = "rollback-only drift controls before enabling LOGIN";
        foreach (var drift in new[] {
            "GRANT SELECT(id) ON migo_booking.allocation TO migo_busy_guard",
            "REVOKE EXECUTE ON FUNCTION migo_busy.observe() FROM migo_busy_a2",
            "ALTER POLICY busy_read ON migo_booking.allocation USING (tenant_id=migo_busy.tenant())",
            "CREATE POLICY extra_read ON migo_booking.allocation FOR SELECT TO migo_busy_guard USING (true)" })
        {
            await using var tx = await owner.BeginTransactionAsync(ct);
            await Exec(owner, drift, ct);
            Check(!await Scalar<bool>(owner, File.ReadAllText(Fixture + "verify.sql"), ct), "undetected profile change");
            await tx.RollbackAsync(ct);
        }
        await VerifyAsync(owner, ct);
        var actors = new List<NpgsqlConnection>();
        try
        {
            stage = "separate physical actors";
            foreach (var name in Readers)
            {
                var password = Secret();
                await Exec(owner, $"ALTER ROLE {name} LOGIN PASSWORD '{password}'; GRANT CONNECT ON DATABASE migo_stand TO {name}", ct);
                var actor = await Open(name, password);
                actors.Add(actor);
                foreach (var denied in new[] {
                    "SELECT state FROM migo_booking.allocation LIMIT 0",
                    "SELECT booking_id FROM migo_d4_confirm.receipt LIMIT 0",
                    "SELECT migo_busy.admitted(clock_timestamp())" })
                {
                    try { await Exec(actor, denied, ct); throw new CheckFailure("unexpected direct permission"); }
                    catch (PostgresException e) when (e.SqlState == PostgresErrorCodes.InsufficientPrivilege) { }
                }
                // Outside the closed read-only RC transaction there is no positive classification.
                Check(await Scalar<string>(actor, "SELECT migo_busy.observe()", ct) == "Unavailable", "read-only scope");
            }
            Check(actors.Append(owner).Append(observer).Select(c => c.ProcessID).Distinct().Count() == Readers.Length + 2, "backend identity");
            await TestAsync(owner, observer, actors, ct);
        }
        finally
        {
            foreach (var actor in actors) await actor.DisposeAsync();
            foreach (var name in Readers)
                await Exec(owner, $"ALTER ROLE {name} NOLOGIN PASSWORD NULL; REVOKE CONNECT ON DATABASE migo_stand FROM {name}", CancellationToken.None);
        }
        await VerifyAsync(owner, ct);
    }

    private static async Task Exec(NpgsqlConnection c, string sql, CancellationToken ct)
    {
        await using var q = new NpgsqlCommand(sql, c);
        await q.ExecuteNonQueryAsync(ct);
    }

    private static async Task<T> Scalar<T>(NpgsqlConnection c, string sql, CancellationToken ct)
    {
        await using var q = new NpgsqlCommand(sql, c);
        return (T)(await q.ExecuteScalarAsync(ct) ?? throw new InvalidOperationException("missing scalar"));
    }

    private static async Task SetupAsync(NpgsqlConnection c, CancellationToken ct)
    {
        stage = "roles";
        await Exec(c, """
            REVOKE ALL ON SCHEMA public FROM PUBLIC;
            CREATE SCHEMA migo_meta AUTHORIZATION migo_owner;
            ALTER DEFAULT PRIVILEGES FOR ROLE migo_owner REVOKE EXECUTE ON FUNCTIONS FROM PUBLIC;
            CREATE SCHEMA migo_extensions AUTHORIZATION migo_bootstrap;
            REVOKE ALL ON SCHEMA migo_extensions FROM PUBLIC;
            CREATE EXTENSION btree_gist WITH SCHEMA migo_extensions VERSION '1.8';
            REVOKE ALL ON ALL FUNCTIONS IN SCHEMA migo_extensions FROM PUBLIC;
            GRANT USAGE ON SCHEMA migo_extensions TO migo_owner;
            """, ct);
        string[] dependencies = ["migo_session_probe_reader", "migo_c1_reader", "migo_c2_writer", "migo_c2_revoker_a",
            "migo_c2_revoker_b", "migo_c7_reader", "migo_d2_reader", "migo_d2_writer", "migo_d2_revoke_guard",
            "migo_d6b2_holder_a", "migo_d6b2_holder_b", "migo_busy_guard"];
        foreach (var role in dependencies.Concat(Readers))
            await Exec(c, $"CREATE ROLE {role} NOLOGIN NOINHERIT NOSUPERUSER NOBYPASSRLS NOCREATEROLE NOCREATEDB NOREPLICATION", ct);

        // Apply the original SQL resources, including their constraints. This is not an EF migration test.
        (string Resource, string Journal, string Timestamp)[] resources = [
            ("CatalogBaseline", "Catalog", "20261216000200"),
            ("SessionStoreBaseline", "SessionStore", "20261216000300"),
            ("BookingLedgerBaseline", "BookingLedger", "20261217000100"),
            ("ConfirmLedgerBaseline", "ConfirmLedger", "20261217000200"),
            ("AvailabilityPolicyBaseline", "AvailabilityPolicy", "20261217000300"),
            ("BookingHoldBaseline", "BookingHold", "20261217000400"),
            ("BookingHoldPromotion", "BookingHoldPromotion", "20261217000500"),
            ("BookingHoldHolder", "BookingHoldHolder", "20261217000600")
        ];
        foreach (var (resource, journal, timestamp) in resources)
        {
            stage = resource;
            var history = $"__{journal}MigrationsHistory";
            var version = $"{timestamp}_{resource}";
            await Exec(c, $"""
                BEGIN;
                SET LOCAL ROLE migo_owner;
                CREATE TABLE migo_meta."{history}" ("MigrationId" varchar(150) PRIMARY KEY, "ProductVersion" varchar(32) NOT NULL);
                {File.ReadAllText($"src/migrations/{resource}.sql")}
                INSERT INTO migo_meta."{history}" VALUES ('{version}','10.0.16');
                COMMIT;
                """, ct);
        }
        stage = "catalog";
        await Exec(c, File.ReadAllText(Fixture + "catalog.sql"), ct);
        await using var tx = await c.BeginTransactionAsync(ct);
        await Exec(c, "SET LOCAL ROLE migo_owner", ct);
        foreach (var file in new[] { "c1-persistent-read", "c1-persistent-read-fixture", "c2-persistent-write",
                     "c2-persistent-write-fixture", "c3-receipt", "c7-move-effects", "d2-joined-session", "d6b2-holder-enrollment" })
        {
            stage = file;
            await Exec(c, File.ReadAllText($"infra/stand/{file}.sql"), ct);
        }
        stage = "read profile";
        await Exec(c, File.ReadAllText(Fixture + "observe.sql"), ct);
        await tx.CommitAsync(ct);
    }
}
