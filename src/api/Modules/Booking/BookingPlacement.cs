using MiGO.Api.Modules.Access;
using Npgsql;
using NpgsqlTypes;

namespace MiGO.Api.Modules.Booking;

// Same D2 scope, transaction and ordered locks as the availability check.
// A null coach requests a single court. Any other ID must match a coach on that same site.
internal static class BookingPlacement
{
    internal static async Task<bool> MatchesAsync(NpgsqlConnection connection, NpgsqlTransaction tx,
        BookingWindow window, PostgresVenueAuthority.ConfirmStamp authority, Guid session, CancellationToken ct)
    {
        await using var q = new NpgsqlCommand("""
            SELECT migo_d5_bridge.matches_placement(@court,@coach,@admission,@permission,@session)
            """, connection, tx);
        q.Parameters.AddWithValue("court", window.Court.Id);
        q.Parameters.Add("coach", NpgsqlDbType.Uuid).Value = window.Coach is { } coach ? coach.Id : DBNull.Value;
        q.Parameters.AddWithValue("admission", authority.Admission);
        q.Parameters.AddWithValue("permission", authority.Permission);
        q.Parameters.AddWithValue("session", session);
        return await q.ExecuteScalarAsync(ct) is true;
    }
}
