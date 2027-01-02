using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text.Json;
using MiGO.Api.Modules.Access;
using MiGO.Api.Modules.Booking;
using MiGO.Api.Modules.Pricing;
using MiGO.Api.Modules.Schedule;

namespace MiGO.Schedule.ReadProbe;

internal sealed partial class ServicePriceOfferProof
{
    // Local transport check. The real handlers and D2 device checks use synthetic
    // assignments, two disjoint starts and memory-only receipts. No database or credentials required.
    private sealed class LocalLesson : IServiceStartReader, IBookingAvailability, IServiceSelectionLookup, IServiceBookingHistory
    {
        internal sealed record Row(SubmittedServiceChoice Choice, HistoricalServicePrice Price, Guid Booking, Guid Snapshot);
        internal readonly ConcurrentDictionary<DateTimeOffset, Row> Receipts = new();

        public ValueTask<ServiceHistoryEntry?> FindAsync(VerifiedVenueCalendarContext actor,
            ServiceHistoryQuery query, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            return ValueTask.FromResult(Receipts.Values.Select(row =>
                new ServiceHistoryEntry(row.Choice.Selection.Venue, row.Booking, row.Choice.Selection.Court,
                    row.Choice.Selection.Coach, row.Price.Start, row.Price.End, row.Price.Zone,
                    row.Price.Currency, row.Price.MinorUnits)).SingleOrDefault(query.Matches));
        }

        public ValueTask<ServiceSlot[]?> ReadStartsAsync(VerifiedVenueCalendarContext actor,
            ServiceStarts page, CancellationToken ct) =>
            ValueTask.FromResult<ServiceSlot[]?>(Enumerable.Range(0, page.Count)
                .Where(i => !Receipts.ContainsKey(page[i].Start))
                .Select(i => ServiceSlot.Project(page[i], "UTC", 0, 0)!).ToArray());

        public ValueTask<AvailabilityDecision> ReadAsync(VerifiedVenueCalendarContext actor,
            BookingWindow window, CancellationToken ct) =>
            ValueTask.FromResult(Receipts.ContainsKey(window.Start) ? AvailabilityDecision.Occupied : AvailabilityDecision.Eligible);

        public ValueTask<PricedConfirmationResult> LookupSelectionAsync(VerifiedVenueCalendarContext actor,
            SubmittedServiceChoice submitted, CancellationToken ct)
        {
            if (!Receipts.TryGetValue(submitted.Selection.Start, out var saved) || submitted != saved.Choice)
                return ValueTask.FromResult(PricedConfirmationResult.Match(
                    ConfirmationLookupResult.From(new(new(ConfirmBookingStatus.Indeterminate),
                        ConfirmBookingPhase.MissingReceipt), submitted.Selection.Venue), null, submitted.Displayed));
            var venue = submitted.Selection.Venue;
            var found = ConfirmationLookupResult.From(new(new(ConfirmBookingStatus.Confirmed,
                new(saved.Booking, saved.Snapshot, venue)), ConfirmBookingPhase.Reconciled), venue);
            return ValueTask.FromResult(PricedConfirmationResult.Match(found, saved.Price, submitted.Displayed));
        }
    }

    // The local harness supplies only the tab and a synthetic read model. No offer,
    // service configuration, login, writer or data protection key travels over stdin.
    private sealed record RestartInput(LessonRestartProof.Handover Tab, Guid Tenant, Guid Venue, Guid Account,
        PostgresVenueAuthority.VenueStamp Stamp, LocalLesson.Row[] Receipts);

    private static async Task RestartAsync(RestartInput input, CancellationToken ct)
    {
        var start = new ProcessStartInfo("dotnet")
        {
            UseShellExecute = false, RedirectStandardInput = true, RedirectStandardOutput = true,
            RedirectStandardError = true, CreateNoWindow = true
        };
        start.ArgumentList.Add(typeof(ServicePriceOfferProof).Assembly.Location);
        start.ArgumentList.Add("--resume-lesson-local");
        start.Environment.Clear();
        foreach (var key in new[] { "PATH", "SystemRoot", "TEMP", "TMP", "TMPDIR" })
            if (Environment.GetEnvironmentVariable(key) is { } value) start.Environment[key] = value;
        using var child = Process.Start(start) ?? throw new ProofFailure("Could not start the replacement lesson host.");
        try
        {
            var errors = child.StandardError.BaseStream.CopyToAsync(Stream.Null, ct);
            var output = child.StandardOutput.ReadToEndAsync(ct);
            await child.StandardInput.WriteLineAsync(JsonSerializer.Serialize(input).AsMemory(), ct);
            child.StandardInput.Close();
            await child.WaitForExitAsync(ct);
            await errors;
            if (child.ExitCode != 0 || (await output).Split('\n').Count(s => s.Trim() == "D5_RESTART_OK") != 1)
                throw new ProofFailure($"The replacement lesson process did not verify both receipts, exit {child.ExitCode}.");
        }
        finally
        {
            if (!child.HasExited)
            {
                child.Kill(entireProcessTree: true);
                await child.WaitForExitAsync();
            }
        }
    }

    internal static async Task<int> CheckLocalOrderAsync(bool resume = false)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var ct = limit.Token;
        var prior = resume
            ? JsonSerializer.Deserialize<RestartInput>(await Console.In.ReadLineAsync(ct) ?? "")
                ?? throw new ProofFailure("Missing synthetic lesson input.")
            : null;
        var tenant = prior?.Tenant ?? Guid.NewGuid();
        var venue = prior?.Venue ?? Guid.NewGuid();
        var account = prior?.Account ?? Guid.NewGuid();
        var service = Guid.NewGuid();
        var version = Guid.NewGuid();
        var actor = new VerifiedVenueCalendarContext("fixture-b", new(Guid.NewGuid(), new(tenant, account)));
        var start = new DateTimeOffset(2044, 1, 15, 14, 5, 0, TimeSpan.Zero);
        var request = new BookingSelectionRequest(venue, new(service, version), Guid.NewGuid(), Guid.NewGuid(), start, 45);
        var calendar = BookingServiceTimes.Parse($$$"""
            [{"tenant":"{{{tenant}}}","venue":"{{{venue}}}","service":"{{{service}}}","version":"{{{version}}}",
              "scheduleRevision":1,"from":"2044-01-01T00:00:00Z","minutes":[30,45],"range":null,
              "court":{"beforeSeconds":300,"afterSeconds":600},"coach":{"beforeSeconds":120,"afterSeconds":180}}]
            """) ?? throw new ProofFailure("No test schedule.");
        var memory = new LocalLesson();
        var earlier = new LocalLesson();
        if (prior is not null)
        {
            if (prior.Receipts.Length != 2) throw new ProofFailure("Missing synthetic receipts.");
            foreach (var row in prior.Receipts)
                memory.Receipts.TryAdd(row.Choice.Selection.Start, row);
        }
        var clock = new Clock(start.AddHours(-2));
        var fixture = new ServicePriceOfferProof(calendar, memory, request, Afternoon);
        var terms = fixture.Terms(actor, false);
        var tariff = TariffVersion.Create(terms.Scope.Tariff, Initial, "XXX",
            [new(new(start, start.AddMinutes(135)), 2600)]) ?? throw new ProofFailure("No test tariff.");
        terms = terms with { Version = tariff };
        var plan = new ServiceLessonRead.Plan("Запад", "UTC", 1, new(request, 2, 90, [30]), terms);
        ServiceLessonRead NewReader() => new(new ServiceOfferBook(calendar, memory, memory, clock, [terms.Version]),
            clock, context => context == actor ? plan : null);
        var staff = new HistoryStaffSessions.Assignment(actor, venue, "Администратор запада");
        var stamp = prior?.Stamp ?? new PostgresVenueAuthority.VenueStamp(1, 1, Guid.NewGuid());
        static string Operation(Guid quote) => "local-west-" + quote.ToString("N");
        int calls = 0;
        await LessonRestartProof.RunAsync(staff,
            (_, _) => ValueTask.FromResult(new HistoryStaffSessions.Access(SessionVerification.Current, stamp)),
            NewReader, Operation, memory, memory, (_, _, pending, ticket, view, _) =>
        {
            var n = Interlocked.Increment(ref calls);
            var selected = n == 1 ? request : request with { Start = start.AddMinutes(90), Minutes = 30 };
            var end = selected.Start.AddMinutes(selected.Minutes);
            long total = n == 1 ? 1800 : 1150;
            var expected = new SubmittedServiceChoice(selected, Operation(view.Quote),
                new(view.Quote, new(selected.Start, end), "XXX", total));
            var price = new HistoricalServicePrice(view.Quote, Afternoon, Initial, 1, clock.Now, clock.Now,
                clock.Now.AddMinutes(5), "UTC", selected.Start, end, "XXX", total + 150, 150, total,
                [new(new(selected.Start, end), 2600)]);
            if (n > 2 || ticket.Staff != staff || ServiceChoiceDocument.Encode(expected) != pending.LookupDocument ||
                !memory.Receipts.TryAdd(selected.Start, new(expected, price, Guid.NewGuid(), Guid.NewGuid())))
                throw new ProofFailure("Invalid local selection.");
            if (n == 1) earlier.Receipts[selected.Start] = memory.Receipts[selected.Start];
            return Task.CompletedTask;
        }, ct, tab => RestartAsync(new(tab, tenant, venue, account, stamp, [.. memory.Receipts.Values]), ct), prior?.Tab,
            new LessonRestoreMismatch(earlier, earlier));
        if (resume)
        {
            if (calls != 0) throw new ProofFailure("Unexpected write during recovery.");
            Console.WriteLine("D5_RESTART_OK");
            return 0;
        }
        if (calls != 2 || memory.Receipts.Values.Select(item => item.Choice.Key).Distinct().Count() != 2)
            throw new ProofFailure("Expected two independent local dispatches.");
        Console.WriteLine("D5 local lesson: interruptions before and after acceptance passed, incomplete backup rejected, joint rollback rejected, independent backup restored into fresh directories, earlier schedule rejected after one match, same path retried, both receipts recovered in new processes, both matched by court time and ID.");
        return 0;
    }
}
