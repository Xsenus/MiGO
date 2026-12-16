using Npgsql;

namespace MiGO.Api.Modules.Access;

// Общая SQL-граница авторитета для карточки и узкой команды. Нет cookie/route adapter или подключения DI.
internal static class PostgresVenueAuthority
{
    internal sealed record Stamp(long Tenant, long Membership, long Session, long Grant, long Data, bool MayMove)
    {
        internal RoleContext RoleContext(BookingSelection selected) => new(selected.Scope, selected.SubjectId, true);
        internal RoleAssignment Assignment(BookingSelection selected) => new(selected.Scope, selected.SubjectId,
            StandRole.VenueAdmin, true, MayMove ? StandPermit.MoveVenueBooking : StandPermit.None);
        internal bool SameAccess(Stamp next) =>
            Tenant == next.Tenant && Membership == next.Membership && Session == next.Session &&
            Grant == next.Grant && MayMove == next.MayMove;
    }

    internal static bool Valid(VerifiedVenueCalendarContext context, Guid venue, Guid booking) =>
        context.RegisteredPublicId is { Length: >= 1 and <= 80 } id && id[0] != '-' && id[^1] != '-' &&
        id.All(ch => char.IsAsciiLetterLower(ch) || char.IsAsciiDigit(ch) || ch == '-') &&
        context.Session.SessionId != Guid.Empty && context.Session.Scope.Valid &&
        venue != Guid.Empty && booking != Guid.Empty;

    internal static async Task<bool> MatchesRouteAsync(NpgsqlDataSource resolver, VerifiedVenueCalendarContext request,
        CancellationToken ct)
    {
        // Resolver работает под отдельным LOGIN и не задаёт область напрямую из параметра клиента.
        await using var c = await resolver.OpenConnectionAsync(ct);
        await using var route = new NpgsqlCommand("""
            SELECT migo_resolver_gate.resolve_tenant('public_id', '', '', @key)
            """, c);
        route.Parameters.AddWithValue("key", request.RegisteredPublicId);
        return await route.ExecuteScalarAsync(ct) is Guid resolved && resolved == request.Session.Scope.TenantId;
    }

    internal static async Task<bool> BindTenantAsync(NpgsqlConnection connection, NpgsqlTransaction tx,
        Guid tenant, CancellationToken ct)
    {
        var expected = tenant.ToString("D");
        await using var bind = new NpgsqlCommand("SELECT set_config('migo.tenant_id', @tenant, true)", connection, tx);
        bind.Parameters.AddWithValue("tenant", expected);
        return await bind.ExecuteScalarAsync(ct) is string value && value == expected;
    }

    internal static async Task<Stamp?> ObserveAsync(NpgsqlConnection connection, NpgsqlTransaction tx,
        BookingSelection selection, Guid sessionId, CancellationToken ct)
    {
        // Одна выборка auth-фактов в statement snapshot, одно время PostgreSQL на весь запрос.
        await using var command = new NpgsqlCommand("""
            WITH observed AS MATERIALIZED (SELECT clock_timestamp() AS now)
            SELECT t.revision, m.revision, s.revision, g.revision, v.data_revision, g.move_allowed
            FROM migo_c1_read.session AS s
            JOIN migo_c1_read.tenant_state AS t ON t.tenant_id = s.tenant_id
            JOIN migo_c1_read.membership AS m ON (m.tenant_id,m.account_id) = (s.tenant_id,s.account_id)
            JOIN migo_c1_read.venue_grant AS g ON (g.tenant_id,g.account_id) = (m.tenant_id,m.account_id)
            JOIN migo_c1_read.venue_calendar_projection AS v ON (v.tenant_id,v.venue_id) = (g.tenant_id,g.venue_id)
            CROSS JOIN observed
            WHERE s.tenant_id=@tenant AND s.session_id=@session AND s.account_id=@subject AND g.venue_id=@venue
              AND t.enabled AND m.active AND g.active AND s.revoked_at IS NULL
              AND s.starts_at <= observed.now AND observed.now < s.expires_at
            """, connection, tx);
        AddScope(command, selection);
        command.Parameters.AddWithValue("subject", selection.SubjectId);
        command.Parameters.AddWithValue("session", sessionId);
        await using var r = await command.ExecuteReaderAsync(ct);
        if (!await r.ReadAsync(ct))
            return null;
        var observed = new Stamp(r.GetInt64(0), r.GetInt64(1), r.GetInt64(2), r.GetInt64(3), r.GetInt64(4), r.GetBoolean(5));
        return await r.ReadAsync(ct) ? null : observed;
    }

    internal static void AddScope(NpgsqlCommand command, BookingSelection selection)
    {
        command.Parameters.AddWithValue("tenant", selection.Scope.TenantId);
        command.Parameters.AddWithValue("venue", selection.Scope.VenueId ?? throw new InvalidOperationException());
    }
}
