using MiGO.Api.Modules.Access;
using MiGO.Api.Modules.Booking;
using MiGO.Api.Modules.Pricing;
using MiGO.Api.Modules.Schedule;
using Npgsql;
using NpgsqlTypes;

namespace MiGO.Schedule.ReadProbe;

// Only the isolated source fixture. Stage ordinary v3 documents through the actual offer book,
// using an artificial clock and a single free UTC court. No production availability decisions.
internal static partial class ServiceHistoryProfile
{
    private const int Size = 1024;
    private static Guid Id(int family, int n) => Guid.Parse($"{family}0000000-0000-0000-0000-{n:D12}");
    private static readonly Guid Tenant = Id(1, 2), Venue = Id(2, 1), Subject = Id(3, 6), Court = Id(3, 1);
    private static readonly VerifiedVenueCalendarContext Actor = new("fixture-b", new(Id(5, 16), new(Tenant, Subject)));
    private static readonly DateTimeOffset First = new(2028, 1, 1, 0, 0, 0, TimeSpan.Zero);

    private sealed class Slots : TimeProvider, IServiceStartReader, IBookingAvailability
    {
        internal DateTimeOffset Now;
        public override DateTimeOffset GetUtcNow() => Now;
        public ValueTask<ServiceSlot[]?> ReadStartsAsync(VerifiedVenueCalendarContext actor,
            ServiceStarts page, CancellationToken ct) =>
            ValueTask.FromResult<ServiceSlot[]?>([ServiceSlot.Project(page[0], "UTC", 0, 0)!]);
        public ValueTask<AvailabilityDecision> ReadAsync(VerifiedVenueCalendarContext actor,
            BookingWindow window, CancellationToken ct) => ValueTask.FromResult(AvailabilityDecision.Eligible);
    }

    private sealed record Item(Guid Booking, DateTimeOffset Start, string Key, byte[] Proof, string Checksum, string Payload)
    {
        internal ServiceHistoryQuery Time => new(Venue, null, Court, Start);
        internal ServiceHistoryQuery Number => new(Venue, Booking, null, null);
    }

    private static async Task<Item[]> PrepareAsync(CancellationToken ct)
    {
        var service = new BookingServiceVersion(Guid.NewGuid(), Guid.NewGuid());
        var calendar = BookingServiceTimes.Parse($$$"""
            [{"tenant":"{{{Tenant}}}","venue":"{{{Venue}}}","service":"{{{service.ServiceId}}}","version":"{{{service.VersionId}}}",
              "scheduleRevision":1,"from":"2027-01-01T00:00:00Z","minutes":[60],"range":null,
              "court":{"beforeSeconds":0,"afterSeconds":0},"coach":null}]
            """) ?? throw new ProofFailure("calendar");
        var scope = new TariffScope(Tenant, Venue, Guid.NewGuid());
        var version = TariffVersion.Create(scope, Guid.NewGuid(), "XXX", [new(new(First, First.AddHours(Size)), 1200)])
            ?? throw new ProofFailure("tariff");
        var terms = new ServicePriceTerms(new(scope, Subject), service, Court, null, version);
        var slots = new Slots();
        var book = new ServiceOfferBook(calendar, slots, slots, slots, [version]);
        var rows = new Item[Size];
        for (int i = 0; i < Size; i++)
        {
            var start = First.AddHours(i);
            slots.Now = start.AddMinutes(-65);
            var selection = new BookingSelectionRequest(Venue, service, Court, null, start, 60);
            var key = $"fixture-d5-history-{i}";
            if (await book.SearchAsync(Actor, selection, 1, 30, terms, start.AddHours(-1), ct) is not [var view])
                throw new ProofFailure("offer");
            var claim = new QuoteClaim(view.QuoteId, new(view.Start, view.End), view.Currency, view.MinorUnits);
            var price = await book.PreparePriceAsync(Actor, selection, terms, claim, key, ct)
                ?? throw new ProofFailure("price");
            var request = ServiceBooking.Command(price.Source.Offer.Window, service, key) with { PriceChecksum = price.Checksum };
            var row = rows[i] = new(Guid.NewGuid(), start, key, request.Fingerprint(), price.Checksum, price.Payload);
            var match = new ServiceHistoryMatch(Actor, row.Time);
            if (!match.Inspect(row.Booking, key, row.Proof, row.Checksum, row.Payload) ||
                match.Result is not { Currency: "XXX", MinorUnits: 1200, Zone: "UTC" })
                throw new ProofFailure("receipt");
        }
        return rows;
    }

    internal static async Task<int> CheckFixtureAsync() =>
        (await PrepareAsync(default)).Length == Size && CheckCadence() ? 0 : 1;

    private static async Task InsertAsync(NpgsqlConnection c, NpgsqlTransaction tx, Item[] rows, CancellationToken ct)
    {
        await PostgresLedgerInsert.LockAsync(c, tx, Tenant, [Court], ct);
        await using var q = new NpgsqlCommand("""
            INSERT INTO migo_d4_confirm.receipt
                (tenant_id,principal_id,operation,command_key,fingerprint,venue_id,booking_id,snapshot_id)
            SELECT @tenant,@subject,'confirm_booking',x.k,x.proof,@venue,x.b,x.s
            FROM unnest(@bookings,@snapshots,@keys,@proofs) AS x(b,s,k,proof);
            INSERT INTO migo_booking.booking(tenant_id,id,current_snapshot_id,state)
            SELECT @tenant,x.b,x.s,'confirmed' FROM unnest(@bookings,@snapshots) AS x(b,s);
            INSERT INTO migo_booking.booking_snapshot(tenant_id,booking_id,id,version,venue_id,game,coach_required)
            SELECT @tenant,x.b,x.s,1,@venue,tstzrange(x.t,x.t+interval '1 hour','[)'),false
            FROM unnest(@bookings,@snapshots,@starts) AS x(b,s,t);
            INSERT INTO migo_booking.snapshot_requirement
                (tenant_id,booking_id,snapshot_id,id,venue_id,kind,game,buffer_before_seconds,buffer_after_seconds)
            SELECT @tenant,x.b,x.s,x.n,@venue,'court',tstzrange(x.t,x.t+interval '1 hour','[)'),0,0
            FROM unnest(@bookings,@snapshots,@needs,@starts) AS x(b,s,n,t);
            INSERT INTO migo_booking.allocation
                (tenant_id,id,venue_id,resource_id,kind,during,state,booking_id,snapshot_id,requirement_id)
            SELECT @tenant,gen_random_uuid(),@venue,@court,'court',tstzrange(x.t,x.t+interval '1 hour','[)'),
                   'confirmed',x.b,x.s,x.n FROM unnest(@bookings,@snapshots,@needs,@starts) AS x(b,s,n,t);
            INSERT INTO migo_d5_availability.service_price
                (tenant_id,venue_id,principal_id,booking_id,snapshot_id,checksum,payload)
            SELECT @tenant,@venue,@subject,x.b,x.s,x.checksum,x.payload
            FROM unnest(@bookings,@snapshots,@checksums,@documents) AS x(b,s,checksum,payload);
            """, c, tx);
        q.Parameters.AddWithValue("tenant", Tenant);
        q.Parameters.AddWithValue("venue", Venue);
        q.Parameters.AddWithValue("subject", Subject);
        q.Parameters.AddWithValue("court", Court);
        q.Parameters.AddWithValue("bookings", rows.Select(r => r.Booking).ToArray());
        q.Parameters.AddWithValue("snapshots", rows.Select(_ => Guid.NewGuid()).ToArray());
        q.Parameters.AddWithValue("needs", rows.Select(_ => Guid.NewGuid()).ToArray());
        q.Parameters.AddWithValue("starts", rows.Select(r => r.Start.UtcDateTime).ToArray());
        q.Parameters.AddWithValue("keys", rows.Select(r => r.Key).ToArray());
        q.Parameters.AddWithValue("proofs", NpgsqlDbType.Array | NpgsqlDbType.Bytea, rows.Select(r => r.Proof).ToArray());
        q.Parameters.AddWithValue("checksums", rows.Select(r => r.Checksum).ToArray());
        q.Parameters.AddWithValue("documents", rows.Select(r => r.Payload).ToArray());
        if (await q.ExecuteNonQueryAsync(ct) != 6 * Size)
            throw new ProofFailure("volume");
    }
}
