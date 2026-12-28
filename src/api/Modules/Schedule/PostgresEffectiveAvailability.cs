using MiGO.Api.Modules.Access;
using MiGO.Api.Modules.Booking;
using Npgsql;

namespace MiGO.Api.Modules.Schedule;

internal readonly record struct EffectiveAvailability(AvailabilityDecision Decision, long Revision = 0);

// Заимствует тот же D4 lease/tx после tenant/resource gate. Не создаёт второй источник занятости.
internal sealed class PostgresEffectiveAvailability(NpgsqlConnection c, NpgsqlTransaction tx)
{
    private const string Latest = """
        WITH latest AS MATERIALIZED (
            SELECT revision FROM migo_d5_availability.publication
            WHERE tenant_id=@tenant AND venue_id=@venue ORDER BY revision DESC LIMIT 1
        ), observed AS MATERIALIZED (SELECT pg_catalog.clock_timestamp() AS now)
        """;
    private const string EditionScope = """
        FROM latest p
        JOIN migo_d5_availability.edition e ON (e.tenant_id,e.venue_id,e.revision)=(@tenant,@venue,p.revision)
        JOIN migo_catalog.venue v ON (v.tenant_id,v.id,v.timezone_name)=(e.tenant_id,e.venue_id,e.zone_name)
        CROSS JOIN observed n
        """;
    private const string Current = "e.valid_from<=n.now AND n.now<e.valid_until";

    internal async ValueTask<EffectiveAvailability> EvaluateAsync(Guid tenant, ConfirmBookingCommand command,
        PostgresVenueAuthority.ConfirmStamp authority, Guid session, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (!command.Valid)
            return new(AvailabilityDecision.Unavailable);
        var result = await EvaluateWindowAsync(tenant, command.Window, authority, session, ct);
        // Keep the command's previous contract: only a complete positive result can pin a revision.
        return result.Decision == AvailabilityDecision.Eligible ? result : new(result.Decision);
    }

    internal async ValueTask<EffectiveAvailability> EvaluateWindowAsync(Guid tenant, BookingWindow command,
        PostgresVenueAuthority.ConfirmStamp authority, Guid session, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (command.PaddedWindows() is not { } windows)
            return new(AvailabilityDecision.Unavailable);

        // Both preview and new confirmations arrive here after the D2, tenant and resource locks.
        // On a lagging or early node reject the FIRST mismatch before inspecting occupancy.
        long? revision = command.ExpectedPublication;
        foreach (var resource in windows.Coach is { } coach ? new[] { windows.Court, coach } : [windows.Court])
        {
            var scoped = new CanonicalResource(tenant, resource.Id);
            var loaded = await LoadAsync(tenant, command.Venue, resource.Id, ct);
            if (loaded is not { } facts || revision is long previous && previous != facts.Revision)
                return new(AvailabilityDecision.Unavailable);
            revision = facts.Revision;

            // Движок, приоритеты и [) 102-02 неизменны. Для пары должны пройти оба полных padded окна.
            var gate = new AvailabilityGate(new BookingLedger(c, tx, facts.Revision, authority, session));
            var result = await gate.EvaluateAsync(facts.Policy, scoped, resource.Time, ct);
            if (result != AvailabilityDecision.Eligible)
                return new(result, facts.Revision);
        }
        return revision is long version ? new(AvailabilityDecision.Eligible, version) : new(AvailabilityDecision.Unavailable);
    }

    internal async ValueTask<bool> StillCurrentAsync(Guid tenant, Guid venue, long revision, CancellationToken ct)
    {
        // После DML проверяем только версия/срок публикации, не конфликтуем со своими новыми allocations.
        await using var q = new NpgsqlCommand(Latest + " SELECT e.revision " + EditionScope + " WHERE " + Current, c, tx);
        BindScope(q, tenant, venue);
        return await q.ExecuteScalarAsync(ct) is long current && current == revision;
    }

    internal async ValueTask<BookingWindow[]?> EligibleGamesAsync(Guid tenant, ServiceStarts page,
        PostgresVenueAuthority.ConfirmStamp authority, Guid session, CancellationToken ct)
    {
        var first = page.First;
        if (first.ExpectedPublication is not long revision ||
            await LoadAsync(tenant, first.Venue, first.Court.Id, ct) is not { } court || court.Revision != revision)
            return null;
        Loaded? coach = null;
        if (first.Coach is { } trainer)
        {
            coach = await LoadAsync(tenant, first.Venue, trainer.Id, ct);
            if (coach?.Revision != revision)
                return null;
        }
        return await page.EligibleAsync(tenant, court.Policy, coach?.Policy,
            new BookingLedger(c, tx, revision, authority, session), ct);
    }

    // Project the complete page against one current catalog zone. The session and caller offsets
    // never enter the calculation. PostgreSQL resolves each endpoint independently across DST.
    internal async ValueTask<ServiceSlot[]?> ReadCurrentSlotsAsync(Guid tenant, BookingWindow[] games,
        long revision, CancellationToken ct)
    {
        if (games.Length == 0 || games.Any(g => g.ExpectedPublication != revision || g.Venue != games[0].Venue))
            return null;
        await using var q = new NpgsqlCommand(Latest + """
             SELECT e.zone_name, g.ordinal,
                    extract(epoch FROM ((g.lo AT TIME ZONE e.zone_name) - (g.lo AT TIME ZONE 'UTC')))::integer,
                    extract(epoch FROM ((g.hi AT TIME ZONE e.zone_name) - (g.hi AT TIME ZONE 'UTC')))::integer
            """ + " " + EditionScope + """

            CROSS JOIN unnest(@starts, @ends) WITH ORDINALITY AS g(lo,hi,ordinal)
            WHERE e.revision=@revision AND
            """ + " " + Current + " ORDER BY g.ordinal", c, tx);
        BindScope(q, tenant, games[0].Venue);
        q.Parameters.AddWithValue("revision", revision);
        q.Parameters.AddWithValue("starts", games.Select(g => g.Start.UtcDateTime).ToArray());
        q.Parameters.AddWithValue("ends", games.Select(g => g.End.UtcDateTime).ToArray());
        await using var rows = await q.ExecuteReaderAsync(ct);
        var slots = new ServiceSlot[games.Length];
        for (int i = 0; i < games.Length; i++)
        {
            if (!await rows.ReadAsync(ct) || rows.GetInt64(1) != i + 1 ||
                ServiceSlot.Project(games[i], rows.GetString(0), rows.GetInt32(2), rows.GetInt32(3)) is not { } slot)
                return null;
            slots[i] = slot;
        }
        return await rows.ReadAsync(ct) ? null : slots;
    }

    internal async ValueTask<Loaded?> LoadAsync(Guid tenant, Guid venue, Guid resource, CancellationToken ct)
    {
        await using var q = new NpgsqlCommand(Latest + """
             SELECT e.revision,lower(e.horizon),upper(e.horizon),r.open_count,r.break_count,r.closed_count,
                    w.kind,w.ordinal,lower(w.span),upper(w.span)
            """ + " " + EditionScope + """

            JOIN migo_d5_availability.resource_scope r ON (r.tenant_id,r.venue_id,r.revision,r.resource_id)=
                (e.tenant_id,e.venue_id,e.revision,@resource)
            LEFT JOIN migo_d5_availability.effective_window w ON (w.tenant_id,w.venue_id,w.revision,w.resource_id)=
                (r.tenant_id,r.venue_id,r.revision,r.resource_id)
            WHERE
            """ + " " + Current + " ORDER BY w.kind,w.ordinal LIMIT @capacity", c, tx);
        BindScope(q, tenant, venue);
        q.Parameters.AddWithValue("resource", resource);
        q.Parameters.AddWithValue("capacity", ScheduleReadLimits.PolicyWindows + 1);
        await using var rows = await q.ExecuteReaderAsync(ct);
        if (!await rows.ReadAsync(ct))
            return null;

        var version = rows.GetInt64(0);
        var horizon = new ScheduleWindow(rows.GetFieldValue<DateTimeOffset>(1),rows.GetFieldValue<DateTimeOffset>(2));
        int[] expected = [rows.GetInt32(3),rows.GetInt32(4),rows.GetInt32(5)];
        List<ScheduleWindow>[] windows = [[],[],[]];
        do
        {
            if (rows.IsDBNull(6))
                continue; // Явные 0/0/0 — полноценный закрытый снимок, не отсутствие источника.
            int kind = rows.GetInt16(6) - 1;
            if (kind is < 0 or >= 3 || rows.GetInt16(7) != windows[kind].Count + 1 ||
                windows[kind].Count >= expected[kind])
                return null;
            var span = new ScheduleWindow(rows.GetFieldValue<DateTimeOffset>(8),rows.GetFieldValue<DateTimeOffset>(9));
            if (!span.Valid || !horizon.Covers(span))
                return null;
            windows[kind].Add(span);
        } while (await rows.ReadAsync(ct));

        if (Enumerable.Range(0,3).Any(group => windows[group].Count != expected[group]))
            return null; // Строка из другой версии/усечённый набор не превращаются в "нет закрытий".
        return new(new(tenant,venue,horizon,windows[0],windows[1],windows[2]),version);
    }

    private static void BindScope(NpgsqlCommand q, Guid tenant, Guid venue)
    {
        q.Parameters.AddWithValue("tenant", tenant);
        q.Parameters.AddWithValue("venue", venue);
    }

    internal sealed record Loaded(AvailabilityPolicy Policy,long Revision);

    private sealed class BookingLedger(NpgsqlConnection c, NpgsqlTransaction tx, long revision,
        PostgresVenueAuthority.ConfirmStamp authority, Guid session) : ICanonicalLedgerReader
    {
        public async ValueTask<ResourceLedgerSnapshot?> ReadAsync(CanonicalResource resource, ScheduleWindow window, int take,
            CancellationToken ct)
        {
            await using var q = new NpgsqlCommand("""
                SELECT venue_id,starts_at,ends_at,state FROM migo_d5_bridge.read_occupancy(
                    @resource,tstzrange(@lo,@hi,'[)'),@take,@revision,@admission,@permission,@session)
                """, c, tx);
            q.Parameters.AddWithValue("resource", resource.ResourceId);
            q.Parameters.AddWithValue("lo", window.Start);
            q.Parameters.AddWithValue("hi", window.End);
            q.Parameters.AddWithValue("take", take);
            q.Parameters.AddWithValue("revision", revision);
            q.Parameters.AddWithValue("admission", authority.Admission);
            q.Parameters.AddWithValue("permission", authority.Permission);
            q.Parameters.AddWithValue("session", session);
            var entries = new List<LedgerEntry>();
            await using var rows = await q.ExecuteReaderAsync(ct);
            while (await rows.ReadAsync(ct))
            {
                // До атомарного освобождения даже истёкший по часам hold остаётся в действующей GiST книге.
                LedgerState? state = rows.GetString(3) switch
                {
                    "confirmed" => LedgerState.Confirmed,
                    "held" => LedgerState.Held,
                    _ => null,
                };
                if (state is null || entries.Count >= ScheduleReadLimits.LedgerEntries)
                    return null;
                var span = new ScheduleWindow(rows.GetFieldValue<DateTimeOffset>(1),rows.GetFieldValue<DateTimeOffset>(2));
                entries.Add(new(resource,rows.GetGuid(0),span,LedgerSource.Booking,state.Value));
            }
            return new(resource,window,LedgerFreshness.Current,entries); // Ноль строк после успешного bounded запроса — Current.
        }
    }
}
