using Npgsql;

namespace MiGO.Api.Modules.Booking;

internal enum ConfirmAvailabilityMode { Persisted = 1, D4FixtureOnly = 2, D6CompanionOnly = 3 }

internal sealed class ConfirmationProfile
{
    internal bool CheckSchedule { get; }
    internal bool RequireEffects { get; }
    internal bool RequirePlacement => ReferenceEquals(this, Persisted);

    private ConfirmationProfile(bool schedule, bool audit) =>
        (CheckSchedule, RequireEffects) = (schedule, audit);

    private static readonly ConfirmationProfile Persisted = new(true, true);
    private static readonly ConfirmationProfile D4Stand = new(false, true);
    private static readonly ConfirmationProfile D6Stand = new(true, false);

    // Selected at construction, never from a request, a missing table or a failed command.
    internal static ConfirmationProfile? Resolve(ConfirmAvailabilityMode mode) => mode switch
    {
        ConfirmAvailabilityMode.Persisted => Persisted,
        ConfirmAvailabilityMode.D4FixtureOnly => D4Stand,
        ConfirmAvailabilityMode.D6CompanionOnly => D6Stand,
        _ => null,
    };

    internal async Task<bool> MatchesDatabaseAsync(NpgsqlConnection connection, NpgsqlTransaction tx,
        CancellationToken ct)
    {
        if (CheckSchedule && RequireEffects)
            return true;

        // Fixture selectors must never relax the regular D5 path, even if a caller
        // selects the wrong constructor argument in server code.
        await using var q = new NpgsqlCommand("""
            SELECT current_database()='migo_stand' AND session_user='migo_d4_writer'
                AND inet_server_addr() IS NULL AND inet_client_addr() IS NULL
                AND current_setting('listen_addresses')=''
                AND current_setting('migo.stand_run',true) LIKE 'migo-stand-%'
                AND CASE WHEN @d4 THEN
                    NOT EXISTS (SELECT FROM pg_catalog.pg_namespace WHERE nspname='migo_d5_availability')
                ELSE
                    NOT EXISTS (SELECT FROM pg_catalog.pg_namespace WHERE nspname='migo_d4_effect')
                    AND EXISTS (SELECT FROM pg_catalog.pg_namespace
                                WHERE nspname IN ('migo_d6b3_gate','migo_d6b4_gate','migo_d6b4b_gate'))
                END
            """, connection, tx);
        q.Parameters.AddWithValue("d4", !CheckSchedule);
        return await q.ExecuteScalarAsync(ct) is true;
    }

    // The writer cannot read the event tables. Check the installed chain from the receipt
    // in the same transaction, without a definer helper or extra grants. No business rows here.
    internal static async Task<bool> EffectsReadyAsync(NpgsqlConnection connection, NpgsqlTransaction tx,
        CancellationToken ct)
    {
        await using var q = new NpgsqlCommand(WriteGuard, connection, tx);
        return await q.ExecuteScalarAsync(ct) is true;
    }

    internal static async Task<bool> HistoryEffectsReadyAsync(NpgsqlConnection connection, NpgsqlTransaction tx,
        CancellationToken ct)
    {
        await using var q = HistoryEffectsCommand(connection, tx);
        await q.PrepareAsync(ct);
        return await q.ExecuteScalarAsync(ct) is true;
    }

    internal static NpgsqlCommand HistoryEffectsCommand(NpgsqlConnection connection, NpgsqlTransaction tx)
    {
        var q = new NpgsqlCommand(HistoryGuard, connection, tx);
        // Server-owned, never taken from the caller. Resolve the name against today's
        // catalogue on every execution instead of retaining a regclass constant in the plan.
        q.Parameters.AddWithValue("receipt", NpgsqlTypes.NpgsqlDbType.Text, "migo_d4_confirm.receipt");
        return q;
    }

    private static readonly string WriteGuard = EffectsSql(history: false);
    private static readonly string HistoryGuard = "/* migo_d5_history_recorder */ " + EffectsSql(history: true);

    private static string EffectsSql(bool history)
    {
        const string prepared = "pg_catalog.to_regclass(@receipt) AND r.relkind='r' AND r.relrowsecurity AND r.relforcerowsecurity";
        const string direct = "'migo_d4_confirm.receipt'::regclass";
        return $"""
            WITH targets AS (
                SELECT r.oid AS receipt, a.oid AS audit, o.oid AS outbox, e.oid AS effects
                FROM pg_catalog.pg_class r
                JOIN pg_catalog.pg_namespace e ON e.nspname='migo_d4_effect'
                JOIN pg_catalog.pg_class a ON a.relnamespace=e.oid AND a.relname='audit_transition'
                JOIN pg_catalog.pg_class o ON o.relnamespace=e.oid AND o.relname='outbox_event'
                WHERE r.oid={(history ? prepared : direct)}
                  AND a.relkind='r' AND o.relkind='r' AND a.relrowsecurity AND a.relforcerowsecurity
                  AND o.relrowsecurity AND o.relforcerowsecurity
            )
            SELECT EXISTS (
                SELECT FROM targets t
                JOIN pg_catalog.pg_trigger g ON g.tgrelid=t.receipt AND g.tgname='d4_record_confirm'
                JOIN pg_catalog.pg_proc p ON p.oid=g.tgfoid AND p.pronamespace=t.effects
                JOIN pg_catalog.pg_roles u ON u.oid=p.proowner
                WHERE current_setting('session_replication_role')='origin'
                  AND g.tgenabled='O' AND NOT g.tgisinternal AND g.tgtype=5 AND g.tgqual IS NULL
                  AND p.proname='record_confirm' AND p.prosecdef AND p.pronargs=0
                  AND u.rolname='migo_d4_recorder' AND NOT u.rolcanlogin AND NOT u.rolsuper AND NOT u.rolbypassrls
                  AND (SELECT count(*)=2
                       FROM pg_catalog.pg_constraint k
                       WHERE ((k.conrelid=t.receipt AND k.confrelid=t.audit AND k.conname='d4_receipt_requires_audit')
                          OR (k.conrelid=t.audit AND k.confrelid=t.outbox AND k.conname='d4_audit_requires_outbox'))
                         AND k.contype='f' AND k.convalidated AND k.conenforced AND k.condeferrable AND k.condeferred
                         AND ARRAY(SELECT x.attname FROM unnest(k.conkey) WITH ORDINALITY AS f(num,ord)
                                   JOIN pg_catalog.pg_attribute x ON x.attrelid=k.conrelid AND x.attnum=f.num
                                   ORDER BY f.ord)=ARRAY['tenant_id','venue_id','booking_id','snapshot_id']::name[]
                         AND ARRAY(SELECT x.attname FROM unnest(k.confkey) WITH ORDINALITY AS f(num,ord)
                                   JOIN pg_catalog.pg_attribute x ON x.attrelid=k.confrelid AND x.attnum=f.num
                                   ORDER BY f.ord)=ARRAY['tenant_id','venue_id','booking_id','snapshot_id']::name[])
            )
            """;
    }
}
