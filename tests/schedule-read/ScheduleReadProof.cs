using System.Data;
using MiGO.Api.Modules.Schedule;
using Npgsql;

namespace MiGO.Schedule.ReadProbe;

internal sealed class ProofFailure(string message) : InvalidOperationException(message);

internal sealed class ScheduleReadProof(NpgsqlConnection writer, NpgsqlConnection reader)
{
    private const string Table = "schedule_read_probe.ledger_fixture";
    private static readonly Guid ClubA = Guid.Parse("10000000-0000-0000-0000-000000000001");
    private static readonly Guid ClubB = Guid.Parse("10000000-0000-0000-0000-000000000002");
    private static readonly Guid Venue = Guid.Parse("20000000-0000-0000-0000-000000000001");
    private static readonly Guid Elsewhere = Guid.Parse("20000000-0000-0000-0000-000000000002");
    private static readonly Guid Coach = Guid.Parse("30000000-0000-0000-0000-000000000003");
    private static readonly Guid Court = Guid.Parse("30000000-0000-0000-0000-000000000001");
    private static readonly DateTimeOffset Day = new(2027, 1, 12, 0, 0, 0, TimeSpan.Zero);

    internal async Task RunAsync(string run, CancellationToken ct)
    {
        Require(await CheckBackendAsync(writer, run, ct) != await CheckBackendAsync(reader, run, ct),
            "Чтение и изменение фикстуры должны идти через разные PostgreSQL backend.");
        await using var absent = new NpgsqlCommand("SELECT to_regnamespace('schedule_read_probe') IS NULL", writer);
        Require(await absent.ExecuteScalarAsync(ct) is true, "Схема проверки уже существует.");

        try
        {
            await using var create = new NpgsqlCommand($"""
                CREATE SCHEMA schedule_read_probe;
                CREATE TABLE {Table} (
                    id integer GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
                    tenant_id uuid NOT NULL, resource_id uuid NOT NULL, venue_id uuid NOT NULL,
                    during tstzrange NOT NULL CHECK (NOT isempty(during)),
                    source integer NOT NULL, state integer NOT NULL
                );
                """, writer);
            await create.ExecuteNonQueryAsync(ct);

            await using (var setup = await writer.BeginTransactionAsync(ct))
            {
                await InsertAsync(setup, ClubA, Coach, Elsewhere, Window(550, 600), ct);
                await InsertAsync(setup, ClubA, Coach, Elsewhere, Window(660, 690), ct);
                await InsertAsync(setup, ClubA, Court, Venue, Window(600, 660), ct);
                await InsertAsync(setup, ClubB, Coach, Venue, Window(625, 645), ct);
                await setup.CommitAsync(ct);
            }

            var adapter = new FixtureReader(reader);
            var service = new ScheduleReader(adapter);
            var request = new ScheduleReadRequest(Venue, Coach, Window(600, 660));
            var scopeA = Scope(ClubA);
            var scopeB = Scope(ClubB);

            RequireSpans(await service.ReadAsync(scopeA, request, ct), Span(600, 660, ScheduleSpanState.Open));
            Require(adapter.LastRows == 0, "Фильтр вернул смежный диапазон, другой ресурс или другой клуб.");

            await using (var write = await writer.BeginTransactionAsync(ct))
            {
                await InsertAsync(write, ClubA, Coach, Elsewhere, Window(580, 615), ct);
                RequireSpans(await service.ReadAsync(scopeA, request, ct), Span(600, 660, ScheduleSpanState.Open));
                Require(adapter.LastRows == 0, "Чтение неожиданно увидело незакоммиченную синтетическую запись.");
                await write.CommitAsync(ct);
            }

            RequireSpans(await service.ReadAsync(scopeA, request, ct),
                Span(600, 615, ScheduleSpanState.Busy), Span(615, 660, ScheduleSpanState.Open));
            Require(adapter.LastRows == 1, "Запись после COMMIT не отфильтрована до одной точной строки.");
            RequireSpans(await service.ReadAsync(scopeB, request, ct),
                Span(600, 625, ScheduleSpanState.Open), Span(625, 645, ScheduleSpanState.Busy),
                Span(645, 660, ScheduleSpanState.Open));
            Require(adapter.LastRows == 1, "Клуб B получил лишние строки.");

            // SQL тот же, но тест намеренно сообщает неполное покрытие в контракте адаптера.
            adapter.ShortenCoverage = true;
            RequireUnavailable(await service.ReadAsync(scopeA, request, ct));
            Require(adapter.LastRows == 1, "Проверка полноты не прошла через реальное чтение PostgreSQL.");
            adapter.ShortenCoverage = false;

            await using (var fill = new NpgsqlCommand($"""
                INSERT INTO {Table} (tenant_id,resource_id,venue_id,during,source,state)
                SELECT @tenant,@resource,@venue,
                    tstzrange(@day + n * interval '2 minutes', @day + n * interval '2 minutes' + interval '1 minute','[)'),
                    1,2
                FROM generate_series(0,258) AS n
                """, writer))
            {
                fill.Parameters.AddWithValue("tenant", ClubA);
                fill.Parameters.AddWithValue("resource", Coach);
                fill.Parameters.AddWithValue("venue", Venue);
                fill.Parameters.AddWithValue("day", Day);
                Require(await fill.ExecuteNonQueryAsync(ct) == 259, "Нужны ровно 259 контрольных назначений.");
            }

            RequireUnavailable(await service.ReadAsync(scopeA, request with { Window = Window(0, 540) }, ct));
            Require(adapter.LastRows == 257 && adapter.Calls == 6,
                "Не доказаны реальный LIMIT 257 и один запрос на каждый синтетический вход.");
        }
        finally
        {
            // Путь очистки независим от дедлайна сценария; внешний launcher также удаляет весь кластер.
            using var cleanupDeadline = new CancellationTokenSource(TimeSpan.FromSeconds(4));
            await using var drop = new NpgsqlCommand("DROP SCHEMA IF EXISTS schedule_read_probe CASCADE", writer);
            await drop.ExecuteNonQueryAsync(cleanupDeadline.Token);
            Require(await absent.ExecuteScalarAsync(cleanupDeadline.Token) is true, "Не удалось удалить схему проверки.");
        }

        Console.WriteLine("Schedule read: two PG18 backends; tenant/resource, [) and LIMIT 257 verified; separate COMMIT is visible to a new read, incomplete coverage rejected, fixture schema removed.");
    }

    private static async Task<int> CheckBackendAsync(NpgsqlConnection connection, string run, CancellationToken ct)
    {
        await using var command = new NpgsqlCommand("""
            SELECT CASE WHEN current_database() = 'migo_stand'
                            AND session_user = 'migo_bootstrap' AND current_user = 'migo_bootstrap'
                            AND current_setting('migo.stand_run', true) = @run
                            AND current_setting('listen_addresses') = ''
                            AND current_setting('server_version_num')::integer BETWEEN 180000 AND 189999
                            AND inet_server_addr() IS NULL AND inet_client_addr() IS NULL
                        THEN pg_backend_pid() ELSE 0 END
            """, connection);
        command.Parameters.AddWithValue("run", run);
        if (await command.ExecuteScalarAsync(ct) is int pid && pid > 0)
            return pid;

        throw new ProofFailure("Schedule read: отклонён сервер без идентичности одноразового PG18 стенда.");
    }

    private async Task InsertAsync(
        NpgsqlTransaction transaction, Guid tenant, Guid resource, Guid site, ScheduleWindow window, CancellationToken ct)
    {
        await using var insert = new NpgsqlCommand($"""
            INSERT INTO {Table} (tenant_id,resource_id,venue_id,during,source,state)
            VALUES (@tenant,@resource,@venue,tstzrange(@lo,@hi,'[)'),1,2)
            """, writer, transaction);
        insert.Parameters.AddWithValue("tenant", tenant);
        insert.Parameters.AddWithValue("resource", resource);
        insert.Parameters.AddWithValue("venue", site);
        insert.Parameters.AddWithValue("lo", window.Start);
        insert.Parameters.AddWithValue("hi", window.End);
        Require(await insert.ExecuteNonQueryAsync(ct) == 1, "Не добавлена контрольная строка.");
    }

    private static ScheduleReadScope Scope(Guid tenant) =>
        new(new(tenant, Coach), new(tenant, Venue, Window(0, 1440), [Window(0, 1440)], [], []));
    private static ScheduleWindow Window(int a, int b) => new(Day.AddMinutes(a), Day.AddMinutes(b));
    private static ScheduleSpan Span(int a, int b, ScheduleSpanState state) => new(Window(a, b), state);

    private static void RequireSpans(ScheduleReadResult result, params ScheduleSpan[] spans) =>
        Require(result.Status == ScheduleReadStatus.Found && result.Spans.SequenceEqual(spans),
            "Не совпали статусы или точное покрытие диапазона.");
    private static void RequireUnavailable(ScheduleReadResult result) =>
        Require(result.Status == ScheduleReadStatus.Unavailable && result.Spans.Count == 0,
            "Неполный снимок не должен становиться частичной или открытой выдачей.");

    private static void Require(bool condition, string message)
    {
        if (!condition)
            throw new ProofFailure(message);
    }

    private sealed class FixtureReader(NpgsqlConnection connection) : ICanonicalLedgerReader
    {
        internal int LastRows { get; private set; }
        internal int Calls { get; private set; }
        internal bool ShortenCoverage { get; set; }

        public async ValueTask<ResourceLedgerSnapshot?> ReadAsync(
            CanonicalResource resource, ScheduleWindow window, int take, CancellationToken cancellation)
        {
            Calls++;
            await using var transaction = await connection.BeginTransactionAsync(IsolationLevel.ReadCommitted, cancellation);
            await using (var mode = new NpgsqlCommand("SET TRANSACTION READ ONLY", connection, transaction))
                await mode.ExecuteNonQueryAsync(cancellation);

            await using var read = new NpgsqlCommand($"""
                SELECT tenant_id, resource_id, venue_id, lower(during), upper(during), source, state
                FROM {Table}
                WHERE tenant_id=@tenant AND resource_id=@resource AND during && tstzrange(@lo,@hi,'[)')
                ORDER BY id
                LIMIT @take
                """, connection, transaction);
            read.Parameters.AddWithValue("tenant", resource.TenantId);
            read.Parameters.AddWithValue("resource", resource.ResourceId);
            read.Parameters.AddWithValue("lo", window.Start.ToUniversalTime());
            read.Parameters.AddWithValue("hi", window.End.ToUniversalTime());
            read.Parameters.AddWithValue("take", take);

            var entries = new List<LedgerEntry>();
            await using (var rows = await read.ExecuteReaderAsync(cancellation))
            {
                while (await rows.ReadAsync(cancellation))
                {
                    entries.Add(new(new(rows.GetGuid(0), rows.GetGuid(1)), rows.GetGuid(2),
                        new(rows.GetFieldValue<DateTimeOffset>(3), rows.GetFieldValue<DateTimeOffset>(4)),
                        (LedgerSource)rows.GetInt32(5), (LedgerState)rows.GetInt32(6)));
                }
            }

            LastRows = entries.Count;
            await transaction.CommitAsync(cancellation);
            var coverage = ShortenCoverage ? window with { End = window.End.AddMinutes(-1) } : window;
            return new(resource, coverage, LedgerFreshness.Current, entries.AsReadOnly());
        }
    }
}
