using System.Security.Cryptography;
using System.Text;

namespace MiGO.Api.Modules.Access;

// Public browser storage namespace only. Issue after D2 authorization. Never accept as proof of access.
// A LocalClub D2 account represents one assignment, even when several share a personal code.
internal static class CalendarPartition
{
    internal static Guid For(BookingSelection assignment)
    {
        if (!assignment.Valid)
            throw new ArgumentException("Expected a complete calendar assignment.", nameof(assignment));

        var scope = assignment.Scope;
        var name = $"migo.calendar.pending.v1/{scope.TenantId:D}/{scope.VenueId:D}/{assignment.SubjectId:D}";
        var digest = SHA256.HashData(Encoding.ASCII.GetBytes(name));
        return new Guid(digest.AsSpan(0, 16), bigEndian: true);
    }
}
