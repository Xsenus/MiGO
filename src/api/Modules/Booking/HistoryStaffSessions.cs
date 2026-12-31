using MiGO.Api.Modules.Access;
using MiGO.Api.Modules.LocalClub;

namespace MiGO.Api.Modules.Booking;

// Private read-only cabinet. The issuer provides a verified D2 assignment on the SAME database.
// Neither the browser ticket nor the page identifier is a database session or a D4 permission.
internal sealed class HistoryStaffSessions(TimeProvider clock,
    Func<string, HistoryStaffSessions.Assignment?> resolve,
    Func<HistoryStaffSessions.Assignment, CancellationToken, ValueTask<SessionVerification>> check)
{
    internal sealed record Assignment(VerifiedVenueCalendarContext Actor, Guid Venue, string Name);
    internal sealed record Ticket(Guid Handle, Guid View, Assignment Staff, DateTimeOffset Until);
    private readonly StaffCodeVerifier codes = new();
    private readonly Lock gate = new();
    private readonly Dictionary<Guid, Ticket> active = [];

    internal async ValueTask<Ticket> LoginAsync(string? code, Guid previous, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var staff = resolve(codes.Verify(code));
        if (staff is null || !PostgresVenueAuthority.ValidContext(staff.Actor) ||
            staff.Venue == Guid.Empty || string.IsNullOrWhiteSpace(staff.Name)) throw new ClubFailure("denied");
        await RequireAsync(staff, ct);
        lock (gate)
        {
            ct.ThrowIfCancellationRequested();
            var now = clock.GetUtcNow();
            foreach (var item in active.Values.Where(item => item.Until <= now).ToArray())
                active.Remove(item.Handle);
            // A stale cookie left after an expiry or restart must not prevent a fresh login.
            // A live staff session must be closed with its own view first.
            if (active.ContainsKey(previous)) throw new ClubFailure("denied");
            if (active.Count >= 32) throw new ClubFailure("limit");
            var ticket = new Ticket(Guid.NewGuid(), Guid.NewGuid(), staff, now.AddMinutes(30));
            active.Add(ticket.Handle, ticket);
            return ticket;
        }
    }

    private async ValueTask RequireAsync(Assignment staff, CancellationToken ct)
    {
        var result = await check(staff, ct);
        ct.ThrowIfCancellationRequested();
        if (result != SessionVerification.Current)
            throw new ClubFailure(result == SessionVerification.Unavailable ? "unavailable" : "denied");
    }

    internal async ValueTask<Ticket> CurrentAsync(Guid handle, Guid? view, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        Ticket ticket;
        lock (gate)
        {
            if (!active.TryGetValue(handle, out var item) || item.Until <= clock.GetUtcNow() ||
                view.HasValue && item.View != view.Value) throw new ClubFailure("denied");
            ticket = item;
        }
        try { await RequireAsync(ticket.Staff, ct); }
        catch (ClubFailure error) when (error.Code == "denied")
        {
            Logout(handle, ticket.View);
            throw;
        }
        RequireOpen(ticket);
        return ticket;
    }

    // Re-check the exact device after an asynchronous directory or receipt read.
    internal void RequireOpen(Ticket ticket)
    {
        lock (gate)
            if (!active.TryGetValue(ticket.Handle, out var actual) || actual != ticket || ticket.Until <= clock.GetUtcNow())
                throw new ClubFailure("denied");
    }

    internal bool Logout(Guid handle, Guid view)
    {
        lock (gate)
            return active.TryGetValue(handle, out var item) && view == item.View && active.Remove(handle);
    }
}
