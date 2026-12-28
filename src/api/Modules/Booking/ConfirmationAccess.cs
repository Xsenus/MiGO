using MiGO.Api.Modules.Access;
using Npgsql;

namespace MiGO.Api.Modules.Booking;

// A server-selected court and optional coach. Neither the tenant nor the subject comes from this window.
internal readonly record struct BookingWindow(Guid Venue, ConfirmResource Court, ConfirmResource? Coach,
    DateTimeOffset Start, DateTimeOffset End)
{
    // Only the trusted service configuration supplies a publication. Plain D4 windows keep their old path.
    internal long? ExpectedPublication { get; init; }
    internal bool Valid => ExpectedPublication is not <= 0 && Venue != Guid.Empty && Court.Valid &&
        (Coach is not { } c || c.Valid && c.Id != Court.Id) &&
        Start.UtcTicks > 0 && End.UtcTicks < DateTime.MaxValue.Ticks &&
        Start.UtcTicks < End.UtcTicks && Start.UtcTicks % 10 == 0 && End.UtcTicks % 10 == 0;
}

// Both the advisory read and confirmation keep the same tenant -> resources order.
// Reconciliation and receipt replay stop before taking resource locks.
internal static class ConfirmationAccess
{
    internal static async Task<bool> EnterTenantAsync(NpgsqlConnection c, NpgsqlTransaction tx,
        StandAccountScope subject, CancellationToken ct)
    {
        if (!await PostgresVenueAuthority.BindAccessScopeAsync(c, tx, subject, VenueSessionAuthority.Durable, ct))
            return false;
        await using var gate = new NpgsqlCommand("SELECT migo_c2_gate.lock_current_tenant()", c, tx);
        return await gate.ExecuteScalarAsync(ct) is true;
    }

    internal static async Task<bool> BindVenueAsync(NpgsqlConnection c, NpgsqlTransaction tx, Guid venue,
        CancellationToken ct)
    {
        var expected = venue.ToString("D");
        await using var q = new NpgsqlCommand("SELECT pg_catalog.set_config('migo.d4_venue_id',@venue,true)", c, tx);
        q.Parameters.AddWithValue("venue", expected);
        return await q.ExecuteScalarAsync(ct) is string value && value == expected;
    }

    internal static async Task<bool> LockWindowAsync(NpgsqlConnection c, NpgsqlTransaction tx,
        BookingSelection scope, Guid session, PostgresVenueAuthority.ConfirmStamp authority,
        BookingWindow window, CancellationToken ct)
    {
        if (scope.Scope.VenueId != window.Venue)
            return false;
        Guid[] ids = window.Coach is { } coach ? [window.Court.Id, coach.Id] : [window.Court.Id];
        await PostgresLedgerInsert.LockAsync(c, tx, scope.Scope.TenantId, ids, ct);
        return await PostgresVenueAuthority.ObserveConfirmAsync(c, tx, scope, session, ct) == authority;
    }
}
