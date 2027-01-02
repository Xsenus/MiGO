using System.Security.Cryptography;
using System.Text.Json;
using MiGO.Api.Modules.Access;
using MiGO.Api.Modules.Booking;
using MiGO.Api.Modules.LocalClub;

namespace MiGO.Schedule.ReadProbe;

internal sealed partial class ServicePriceOfferProof
{
    internal async Task CheckLessonWebAsync(ServiceBooking booking, PostgresServiceBookingHistory history,
        VerifiedVenueCalendarContext a, VerifiedVenueCalendarContext b, CancellationToken ct)
    {
        var east = new ServiceLessonRead.Plan("Берлин", "Europe/Berlin", 1,
            new(choice, 2, 30, [90]), Extended(a, true));
        var west = new ServiceLessonRead.Plan("Запад", "UTC", 1,
            new(choice, 2, 30, [30, 60, 90]), Extended(b, false));
        var clock = TimeProvider.System;
        var offers = booking.CreateOfferBook(clock, [east.Terms.Version, west.Terms.Version]);
        var read = new ServiceLessonRead(offers, clock, actor => actor == a ? east : actor == b ? west : null);

        var actors = new[] { a, b };
        var codes = actors.Select(_ => Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(12))).ToArray();
        var profiles = actors.Select((actor, index) => new HistoryStaffSessions.Assignment(actor, choice.Venue,
            index == 0 ? "Администратор площадок" : "Администратор запада")).ToArray();
        var byCode = Enumerable.Range(0, actors.Length).ToDictionary(i => StaffCodeVerifier.Digest(codes[i]), i => profiles[i]);
        var sessions = new HistoryStaffSessions(clock, digest => byCode.GetValueOrDefault(digest), history.CheckStaffAsync);
        var key = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32));
        await using var app = StandReceiptHost.CreateReceiptProofHost();
        HistoryStaffHost.Map(app, key, sessions, null, ct, read);
        await app.StartAsync(ct);
        try
        {
            var api = StandReceiptHost.ReceiptProofAddress(app).Port;
            await ServiceHistoryWebProof.RunWebAsync(JsonSerializer.Serialize(new { api, key, codes }), ct, lessons: true);
        }
        finally
        {
            await app.StopAsync(CancellationToken.None);
        }
    }
}
