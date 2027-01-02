using MiGO.Api.Modules.Access;
using MiGO.Api.Modules.Booking;
using MiGO.Api.Modules.Operations;
using MiGO.Api.Modules.Pricing;

namespace MiGO.Schedule.ReadProbe;

internal sealed partial class ServicePriceOfferProof
{
    private async Task CheckDraftStartsAsync(ServiceBooking booking, VerifiedVenueCalendarContext a,
        VerifiedVenueCalendarContext b, ServicePriceTerms left, ServicePriceTerms right, bool occupied, CancellationToken ct)
    {
        var reader = booking.TariffStarts();
        var clock = new Clock(choice.Start.AddHours(-2));
        var sessions = new StandIdentityBoundary(clock, new[] { a, b }.Select(actor =>
            new StandSessionFact(actor.Session, clock.Now.AddHours(-1), clock.Now.AddHours(1))),
            [a.Session.Scope, b.Session.Scope], []);
        var audit = new StandAuditJournal([a.Session.Scope.TenantId, b.Session.Scope.TenantId], clock, 4, 4096);
        var rates = new TariffSource([left.Version, right.Version], archiveCapacity: 2);
        await VerifyAsync(a, b, left, true, occupied ? [120] : [0, 30, 120],
            occupied ? [1350] : [1100, 1350, 1350], occupied ? [0] : [1350, 1350, 0]);
        await VerifyAsync(b, a, right, false, [0, 30, 60, 90, 120],
            [1800, 1800, 1800, 1800, 1800], [1800, 1800, 1800, 1700, 1500]);

        async Task VerifyAsync(VerifiedVenueCalendarContext actor, VerifiedVenueCalendarContext other,
            ServicePriceTerms terms, bool owner, int[] starts, long[] current, long[] proposed)
        {
            var scope = terms.Scope.Tariff;
            var zone = owner ? TimeZoneInfo.FindSystemTimeZoneById("Europe/Berlin") : TimeZoneInfo.Utc;
            var venue = new RoleScope(scope.TenantId, RoleScopeKind.Venue, scope.VenueId);
            var role = owner ? StandRole.ClubOwner : StandRole.VenueAdmin;
            var grant = owner ? new RoleScope(scope.TenantId, RoleScopeKind.Tenant) : venue;
            var staff = new TariffOperator(actor.Session, venue, role);
            var editor = new VenueTariffEditor(scope, rates, sessions, audit);
            if (!editor.TryRefresh(new(scope, 1, zone, true,
                [new(grant, actor.Session.Scope.AccountId, role, true, StandPermit.ChangeTariff)],
                AdminEdit: !owner, SameDay: true)))
                throw new ProofFailure("Could not configure the tariff desk.");
            DateTimeOffset Local(int minute) => TimeZoneInfo.ConvertTime(choice.Start.AddMinutes(minute), zone);
            RateChange Change(int from, int to, long rate) => new(scope, 1, terms.Version.Id, "XXX",
                new(new(Local(from), Local(to)), rate));
            var draft = owner ? editor.PreviewRates(staff, [Change(120, 165, 0), Change(0, 30, 1800)])
                : editor.Preview(staff, Change(120, 165, 2000));
            if (draft is null)
                throw new ProofFailure("Could not prepare the free start comparison.");

            // In B the shorter game ends just as the proposed rate takes effect.
            if (!owner)
            {
                var options = new ServiceStartSearch(choice with { Start = Local(90) }, 1, 1, [75, 30, 60]);
                var mixed = await reader.ReadAsync(actor, options, terms, editor, staff, draft, ct);
                if (mixed is null ||
                    !mixed.Rows.Select(r => r.Current.Amount?.MinorUnits).SequenceEqual(new long?[] { 1200, 1800, 2400, 3000 }) ||
                    !mixed.Rows.Select(r => r.Proposed.Amount?.MinorUnits).SequenceEqual(new long?[] { 1200, 1700, 2200, 2700 }) ||
                    mixed.Rows.Where((r, i) => !r.Slot.Start.EqualsExact(Local(90)) ||
                        !r.Slot.End.EqualsExact(Local(120 + i * 15))).Any())
                    throw new ProofFailure("Duration preview lost a rate boundary or changed the displayed end.");
            }

            ValueTask<ServiceTariffStarts?> Read(VerifiedVenueCalendarContext context) =>
                reader.ReadAsync(context, choice, 5, 30, terms, editor, staff, draft, ct);
            if (await Read(other) is not null ||
                await Read(actor with { RegisteredPublicId = other.RegisteredPublicId }) is not null ||
                await Read(actor) is not { CurrentRevision: 1, Currency: "XXX" } page ||
                !page.Rows.Select(r => r.Current.Amount?.MinorUnits).SequenceEqual(current.Select(x => (long?)x)) ||
                !page.Rows.Select(r => r.Proposed.Amount?.MinorUnits).SequenceEqual(proposed.Select(x => (long?)x)) ||
                page.Rows.Where((r, i) => !r.Slot.Start.EqualsExact(Local(starts[i])) ||
                    !r.Slot.End.EqualsExact(Local(starts[i] + 45))).Any() ||
                rates.Read(scope) != draft.Before || Rows(audit, scope) is not [])
                throw new ProofFailure("Free start preview changed the plan or lost the original D5 placement.");
        }
    }
}
