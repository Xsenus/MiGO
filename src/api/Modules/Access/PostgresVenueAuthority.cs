using Npgsql;

namespace MiGO.Api.Modules.Access;

// LegacyFixture сохраняет отдельные принятые пробы C1–C7. D2 выбирается явно и никогда не читает legacy session.
internal enum VenueSessionAuthority { Durable = 1, LegacyFixture = 2 }

// Общая SQL-граница авторитета для карточки и узкой команды. Нет cookie/route adapter или подключения DI.
internal static class PostgresVenueAuthority
{
    internal sealed record Stamp(long Tenant, long Membership, long Session, long Grant, long Data, bool MayMove,
        Guid? Admission, BookingReadView View, Guid? ProfileId)
    {
        internal RoleContext RoleContext(BookingSelection selected) => new(selected.Scope, selected.SubjectId, true);
        internal RoleAssignment Assignment(BookingSelection selected) => (View, ProfileId) switch
        {
            (BookingReadView.ClientOwn, Guid id) when id != Guid.Empty =>
                new(selected.Scope, selected.SubjectId, StandRole.Client, true),
            (BookingReadView.CoachOwn, Guid id) when id != Guid.Empty =>
                new(selected.Scope, selected.SubjectId, StandRole.Coach, true),
            (BookingReadView.VenueCalendar, null) => new(selected.Scope, selected.SubjectId, StandRole.VenueAdmin, true,
                MayMove ? StandPermit.MoveVenueBooking : StandPermit.None),
            _ => default
        };
        internal bool SameAccess(Stamp next) =>
            Tenant == next.Tenant && Membership == next.Membership && Session == next.Session &&
            Grant == next.Grant && MayMove == next.MayMove && Admission == next.Admission &&
            View == next.View && ProfileId == next.ProfileId;
    }

    internal static bool Valid(VerifiedVenueCalendarContext context, Guid venue, Guid booking) =>
        ValidContext(context) && venue != Guid.Empty && booking != Guid.Empty;

    internal static bool ValidContext(VerifiedVenueCalendarContext context) =>
        context.RegisteredPublicId is { Length: >= 1 and <= 80 } id && id[0] != '-' && id[^1] != '-' &&
        id.All(ch => char.IsAsciiLetterLower(ch) || char.IsAsciiDigit(ch) || ch == '-') &&
        context.Session.SessionId != Guid.Empty && context.Session.Scope.Valid;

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

    internal static Task<bool> BindTenantAsync(NpgsqlConnection connection, NpgsqlTransaction tx,
        Guid tenant, CancellationToken ct) => BindAsync(connection, tx, tenant, null, ct);

    internal static Task<bool> BindAccessScopeAsync(NpgsqlConnection connection, NpgsqlTransaction tx,
        StandAccountScope scope, VenueSessionAuthority authority, CancellationToken ct)
    {
        if (!scope.Valid || authority is not (VenueSessionAuthority.Durable or VenueSessionAuthority.LegacyFixture))
            return Task.FromResult(false);
        return BindAsync(connection, tx, scope.TenantId,
            authority == VenueSessionAuthority.Durable ? scope.AccountId : null, ct);
    }

    private static async Task<bool> BindAsync(NpgsqlConnection connection, NpgsqlTransaction tx,
        Guid tenant, Guid? subject, CancellationToken ct)
    {
        if (tenant == Guid.Empty || tx.Connection != connection)
            return false;

        // PostgreSQL may leave an empty custom setting after transaction rollback.
        // Filter before either SET LOCAL so a different club cannot replace a live binding.
        await using var bind = new NpgsqlCommand("""
            SELECT pg_catalog.set_config('migo.tenant_id', @tenant, true),
                   CASE WHEN @subject IS NOT NULL
                        THEN pg_catalog.set_config('migo.session_subject_id', @subject, true) END
            WHERE coalesce(nullif(pg_catalog.current_setting('migo.tenant_id', true), ''), @tenant) = @tenant
            """, connection, tx);
        var tenantText = tenant.ToString("D");
        var subjectText = subject?.ToString("D");
        bind.Parameters.AddWithValue("tenant", tenantText);
        bind.Parameters.AddWithValue("subject", NpgsqlTypes.NpgsqlDbType.Text, (object?)subjectText ?? DBNull.Value);
        await using var row = await bind.ExecuteReaderAsync(ct);
        return await row.ReadAsync(ct) && row.GetString(0) == tenantText &&
            (subjectText is null || row.GetString(1) == subjectText);
    }

    internal static async Task<Stamp?> ObserveAsync(NpgsqlConnection connection, NpgsqlTransaction tx,
        BookingSelection selection, Guid sessionId, VenueSessionAuthority authority, CancellationToken ct)
    {
        // Оба SQL полностью статичны. D2 объединяет D1 и permission в одном snapshot этой же tx; fallback нет.
        var sql = authority switch
        {
            VenueSessionAuthority.Durable => DurableSql,
            VenueSessionAuthority.LegacyFixture => LegacySql,
            _ => throw new InvalidOperationException("Не указан внутренний источник факта сессии."),
        };
        await using var command = new NpgsqlCommand(sql, connection, tx);
        AddScope(command, selection);
        command.Parameters.AddWithValue("subject", selection.SubjectId);
        command.Parameters.AddWithValue("session", sessionId);
        await using var r = await command.ExecuteReaderAsync(ct);
        if (!await r.ReadAsync(ct))
            return null;
        var observed = new Stamp(r.GetInt64(0), r.GetInt64(1), r.GetInt64(2), r.GetInt64(3), r.GetInt64(4), r.GetBoolean(5),
            r.IsDBNull(6) ? null : r.GetGuid(6), BookingReadView.VenueCalendar, null);
        return await r.ReadAsync(ct) ? null : observed;
    }

    private const string LegacySql = """
        WITH observed AS MATERIALIZED (SELECT clock_timestamp() AS now)
        SELECT t.revision, m.revision, s.revision, g.revision, v.data_revision, g.move_allowed, NULL::uuid
        FROM migo_c1_read.session AS s
        JOIN migo_c1_read.tenant_state AS t ON t.tenant_id = s.tenant_id
        JOIN migo_c1_read.membership AS m ON (m.tenant_id,m.account_id) = (s.tenant_id,s.account_id)
        JOIN migo_c1_read.venue_grant AS g ON (g.tenant_id,g.account_id) = (m.tenant_id,m.account_id)
        JOIN migo_c1_read.venue_calendar_projection AS v ON (v.tenant_id,v.venue_id) = (g.tenant_id,g.venue_id)
        CROSS JOIN observed
        WHERE s.tenant_id=@tenant AND s.session_id=@session AND s.account_id=@subject AND g.venue_id=@venue
          AND t.enabled AND m.active AND g.active AND s.revoked_at IS NULL
          AND s.starts_at <= observed.now AND observed.now < s.expires_at
        """;

    private const string CurrentSessionCte = "WITH current_session AS MATERIALIZED (" + PostgresVerifiedSessionStore.CurrentRowsSql + ") ";

    internal static async Task<Stamp?> ObserveProfileAsync(NpgsqlConnection connection, NpgsqlTransaction tx,
        BookingSelection selection, Guid sessionId, BookingReadView view, CancellationToken ct)
    {
        // Два закрытых SQL-профиля. Идентификатор ресурса или клиента задаёт только текущий допуск D1.
        var profiles = view switch
        {
            BookingReadView.ClientOwn => "SELECT tenant_id,account_id,admission_id,venue_id,grant_id,client_id AS profile_id " +
                "FROM migo_d2_scope.client_admission WHERE revoked_at IS NULL",
            BookingReadView.CoachOwn => "SELECT tenant_id,account_id,admission_id,venue_id,grant_id,coach_id AS profile_id " +
                "FROM migo_d2_scope.coach_admission WHERE revoked_at IS NULL",
            _ => throw new ArgumentOutOfRangeException(nameof(view))
        };
        await using var command = new NpgsqlCommand(CurrentSessionCte + ", profiles AS (" + profiles + ") " + """
            SELECT t.revision,p.grant_id,v.data_revision,s.admission_id,p.profile_id
            FROM current_session s
            JOIN migo_c1_read.tenant_state t ON t.tenant_id=s.tenant_id
            JOIN profiles p ON (p.tenant_id,p.account_id,p.admission_id)=(s.tenant_id,s.account_id,s.admission_id)
            JOIN migo_c1_read.venue_calendar_projection v ON (v.tenant_id,v.venue_id)=(p.tenant_id,p.venue_id)
            WHERE p.venue_id=@venue AND t.enabled
            """, connection, tx);
        AddScope(command, selection);
        command.Parameters.AddWithValue("subject", selection.SubjectId);
        command.Parameters.AddWithValue("session", sessionId);
        await using var rows = await command.ExecuteReaderAsync(ct);
        if (!await rows.ReadAsync(ct))
            return null;
        var observed = new Stamp(rows.GetInt64(0), 0, 0, rows.GetInt64(1), rows.GetInt64(2), false,
            rows.GetGuid(3), view, rows.GetGuid(4));
        return await rows.ReadAsync(ct) ? null : observed;
    }

    // Общие текущие D2 факты. Projection относится к карточке C1, а не к подтверждению новой D3 книги.
    private const string DurableVenueFacts = """

        FROM current_session s
        JOIN migo_c1_read.tenant_state AS t ON t.tenant_id=s.tenant_id
        JOIN migo_d2_scope.venue_admission AS a
          ON (a.tenant_id,a.account_id,a.admission_id)=(s.tenant_id,s.account_id,s.admission_id)
        JOIN migo_c1_read.venue_grant AS g ON (g.tenant_id,g.account_id,g.venue_id)=(a.tenant_id,a.account_id,a.venue_id)

        """;

    private const string DurableSql = CurrentSessionCte +
        "SELECT t.revision,0::bigint,0::bigint,g.revision,v.data_revision,g.move_allowed,s.admission_id " + DurableVenueFacts + """
        JOIN migo_c1_read.venue_calendar_projection AS v ON (v.tenant_id,v.venue_id)=(a.tenant_id,a.venue_id)
        WHERE a.venue_id=@venue AND t.enabled AND g.active
        """;

    // Only the shared venue boundary. Each caller still needs its own action
    // policy. In particular a staff member is not implicitly a venue admin.
    internal sealed record VenueStamp(long TenantRevision, long GrantRevision, Guid Admission);

    internal const string VenueSql = CurrentSessionCte +
        "SELECT t.revision,g.revision,s.admission_id " + DurableVenueFacts +
        "WHERE a.venue_id=@venue AND t.enabled AND g.active";

    internal static async Task<VenueStamp?> ObserveVenueAsync(NpgsqlTransaction tx, BookingSelection scope,
        Guid session, CancellationToken ct)
    {
        if (!scope.Valid || session == Guid.Empty) return null;
        await using var q = new NpgsqlCommand(VenueSql, tx.Connection, tx);
        AddScope(q, scope);
        q.Parameters.AddWithValue("session", session);
        q.Parameters.AddWithValue("subject", scope.SubjectId);
        await using var rows = await q.ExecuteReaderAsync(ct);
        if (!await rows.ReadAsync(ct)) return null;
        var found = new VenueStamp(rows.GetInt64(0), rows.GetInt64(1), rows.GetGuid(2));
        return await rows.ReadAsync(ct) ? null : found;
    }

    internal sealed record ConfirmStamp(long TenantRevision, long VenueGrantRevision, Guid Admission, Guid Permission);

    // Both the selector and an individual read require this exact D2 session, admission,
    // active venue grant and D4 action permission. The Move permission is independent.
    private const string ConfirmFacts = DurableVenueFacts + """
        JOIN migo_d4_confirm.venue_permission p ON (p.tenant_id,p.principal_id,p.admission_id,p.venue_id)=
            (a.tenant_id,a.account_id,a.admission_id,a.venue_id)
        WHERE t.enabled AND g.active AND p.revoked_at IS NULL
        """;

    internal sealed record ConfirmVenue(Guid Venue, ConfirmStamp Authority);

    internal static async Task<ConfirmVenue[]?> ConfirmVenuesAsync(NpgsqlTransaction tx,
        StandSessionSelection session, Guid[] venues, CancellationToken ct)
    {
        if (!session.Scope.Valid || session.SessionId == Guid.Empty || venues.Length is 0 or > 32) return null;
        await using var q = new NpgsqlCommand(CurrentSessionCte +
            "SELECT a.venue_id,t.revision,g.revision,s.admission_id,p.permission_id " + ConfirmFacts +
            " AND a.venue_id=ANY(@venues) ORDER BY a.venue_id LIMIT 33", tx.Connection, tx);
        q.Parameters.AddWithValue("tenant", session.Scope.TenantId);
        q.Parameters.AddWithValue("subject", session.Scope.AccountId);
        q.Parameters.AddWithValue("session", session.SessionId);
        q.Parameters.AddWithValue("venues", venues);
        var result = new List<ConfirmVenue>();
        await using var rows = await q.ExecuteReaderAsync(ct);
        while (await rows.ReadAsync(ct))
        {
            var venue = rows.GetGuid(0);
            if (result.Count >= venues.Length || result.LastOrDefault()?.Venue == venue) return null;
            result.Add(new(venue, new(rows.GetInt64(1), rows.GetInt64(2), rows.GetGuid(3), rows.GetGuid(4))));
        }
        return result.ToArray();
    }

    internal static Task<ConfirmStamp?> ObserveConfirmAsync(NpgsqlConnection c, NpgsqlTransaction tx,
        BookingSelection scope, Guid session, CancellationToken ct) =>
        ReadConfirmStampAsync(c, tx, scope, session, prepareHistory: false, ct);

    internal static Task<ConfirmStamp?> ObserveHistoryPermissionAsync(NpgsqlConnection c, NpgsqlTransaction tx,
        BookingSelection scope, Guid session, CancellationToken ct) =>
        ReadConfirmStampAsync(c, tx, scope, session, prepareHistory: true, ct);

    private static async Task<ConfirmStamp?> ReadConfirmStampAsync(NpgsqlConnection c, NpgsqlTransaction tx,
        BookingSelection scope, Guid session, bool prepareHistory, CancellationToken ct)
    {
        // Та же D2 сессия/площадка, но отдельный token разрешения действия; move_allowed не участвует.
        const string sql = CurrentSessionCte +
            "SELECT t.revision,g.revision,s.admission_id,p.permission_id " + ConfirmFacts +
            " AND a.venue_id=@venue";
        // Give the pooled history statement its own text identity. No access decision is
        // reused. Every execution binds all four UUIDs and evaluates the live D2 clock.
        const string history = "/* migo_d5_history_permission */ " + sql;
        await using var q = new NpgsqlCommand(prepareHistory ? history : sql, c, tx);
        AddScope(q, scope);
        q.Parameters.AddWithValue("session", session);
        q.Parameters.AddWithValue("subject", scope.SubjectId);
        if (prepareHistory) await q.PrepareAsync(ct);
        await using var rows = await q.ExecuteReaderAsync(ct);
        if (!await rows.ReadAsync(ct))
            return null;
        var found = new ConfirmStamp(rows.GetInt64(0), rows.GetInt64(1), rows.GetGuid(2), rows.GetGuid(3));
        return await rows.ReadAsync(ct) ? null : found;
    }

    internal static void AddScope(NpgsqlCommand command, BookingSelection selection)
    {
        command.Parameters.AddWithValue("tenant", selection.Scope.TenantId);
        command.Parameters.AddWithValue("venue", selection.Scope.VenueId ?? throw new InvalidOperationException());
    }
}
