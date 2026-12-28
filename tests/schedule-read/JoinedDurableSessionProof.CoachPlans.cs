using System.Text.Json;
using MiGO.Api.Modules.Access;
using Npgsql;

namespace MiGO.Schedule.ReadProbe;

internal static partial class JoinedDurableSessionProof
{
    private static async Task CheckCoachPlansAsync(NpgsqlConnection control, NpgsqlDataSource source,
        VerifiedVenueCalendarContext context, bool withArchive, CancellationToken ct)
    {
        await using (var analyze = new NpgsqlCommand("""
            ANALYZE migo_c1_read.booking, migo_d2_scope.booking_coach, migo_c1_read.venue_calendar_projection
            """, control))
            await analyze.ExecuteNonQueryAsync(ct);
        await using var c = await source.OpenConnectionAsync(ct);
        await using var tx = await c.BeginTransactionAsync(ct);
        await ExecuteAsync("SET TRANSACTION READ ONLY");
        var session = context.Session;
        Require(await PostgresVenueAuthority.BindAccessScopeAsync(c, tx, session.Scope, VenueSessionAuthority.Durable, ct),
            "Не задан контекст тренера для проверки планов.");
        await using (var bind = new NpgsqlCommand("SELECT pg_catalog.set_config('migo.d2_session_id', @id, true)", c, tx))
        {
            bind.Parameters.AddWithValue("id", session.SessionId.ToString("D"));
            await bind.ExecuteScalarAsync(ct);
        }
        var selection = new BookingSelection(new(B, RoleScopeKind.Venue, A1), session.Scope.AccountId);
        var stamp = await PostgresVenueAuthority.ObserveProfileAsync(c, tx, selection, session.SessionId,
            BookingReadView.CoachOwn, ct) ?? throw new ProofFailure("Нет допуска тренера B1 для проверки планов.");
        var coach = Id("30000000", 3);
        Require(stamp.ProfileId == coach && stamp.Data > 0, "Не подтверждён профиль тренера B1.");

        if (!withArchive)
            await CheckAsync(card: false, window: false);
        await CheckAsync(card: false, window: true);
        await CheckAsync(card: true, window: false);
        await tx.CommitAsync(ct);

        async Task ExecuteAsync(string sql)
        {
            await using var command = new NpgsqlCommand(sql, c, tx);
            await command.ExecuteNonQueryAsync(ct);
        }

        async Task CheckAsync(bool card, bool window)
        {
            // Для PREPARE переводим только имена параметров SQL адаптера в позиции PostgreSQL.
            var sql = PostgresVenueBookingRead.CoachSql(card, window)
                .Replace("@tenant", "$1").Replace("@venue", "$2").Replace("@profile", "$3")
                .Replace("@revision", "$4").Replace("@take", "$5").Replace("@id", "$6")
                .Replace("@since", "$6").Replace("@until", "$7");
            var types = card ? ",uuid" : window ? ",timestamptz,timestamptz" : "";
            await ExecuteAsync($"PREPARE d2_coach_probe(uuid,uuid,uuid,bigint,integer{types}) AS {sql}");

            // EXECUTE получает только типизированные значения этой синтетической площадки.
            var take = card ? 2 : ScopedBookingReader.ListTake;
            var args = FormattableString.Invariant($"'{B:D}','{A1:D}','{coach:D}',{stamp.Data},{take}");
            if (card)
                args += $",'{Id("40000000", 1):D}'";
            if (window)
                args += ",TIMESTAMPTZ '2030-01-02 14:30+00',TIMESTAMPTZ '2030-01-02 15:30+00'";
            const string explain = "EXPLAIN (ANALYZE, BUFFERS, SETTINGS, TIMING OFF, FORMAT JSON) ";
            await using var command = new NpgsqlCommand(explain + $"EXECUTE d2_coach_probe({args})", c, tx);
            foreach (var mode in new[] { "force_custom_plan", "force_generic_plan" })
            {
                await ExecuteAsync($"SET LOCAL plan_cache_mode = {mode}");
                using var plan = JsonDocument.Parse((string)(await command.ExecuteScalarAsync(ct)
                    ?? throw new ProofFailure("Нет плана чтения расписания тренера.")));
                var root = plan.RootElement[0].GetProperty("Plan");
                var bookings = ScanWork(root, "booking");
                var assignments = ScanWork(root, "booking_coach");
                var shape = card ? "карточка" : window ? "период" : "список";
                Require(root.GetProperty("Actual Rows").GetDouble() == (card ? 1 : 2) &&
                        bookings > 0 && assignments > 0 && bookings + assignments < 100,
                    $"План B1 ({shape}, {mode}, архив={withArchive}): booking={bookings}, booking_coach={assignments}.");
            }
            await using var counts = new NpgsqlCommand("""
                SELECT from_sql AND custom_plans=1 AND generic_plans=1
                FROM pg_catalog.pg_prepared_statements WHERE name='d2_coach_probe'
                """, c, tx);
            Require(await counts.ExecuteScalarAsync(ct) is true, "Не проверены оба режима плана тренера.");
            await ExecuteAsync("DEALLOCATE d2_coach_probe");
        }

        // Включаем подзапросы RLS и дочерние bitmap-сканы. Пустой поиск тоже стоит одного прохода.
        static double ScanWork(JsonElement node, string table, bool bitmapParent = false)
        {
            var matches = node.TryGetProperty("Relation Name", out var name) ? name.GetString() == table :
                bitmapParent && node.GetProperty("Node Type").GetString() is "BitmapAnd" or "BitmapOr" or "Bitmap Index Scan";
            var work = 0d;
            if (matches)
            {
                var rows = node.GetProperty("Actual Rows").GetDouble();
                if (node.TryGetProperty("Rows Removed by Filter", out var filtered))
                    rows += filtered.GetDouble();
                if (node.TryGetProperty("Rows Removed by Index Recheck", out var rechecked))
                    rows += rechecked.GetDouble();
                work = Math.Max(1, rows) * node.GetProperty("Actual Loops").GetDouble();
            }
            if (node.TryGetProperty("Plans", out var children))
                foreach (var child in children.EnumerateArray())
                    work += ScanWork(child, table, matches);
            return work;
        }
    }
}
