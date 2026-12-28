using MiGO.Api.Modules.Access;
using MiGO.Api.Modules.Schedule;
using MiGO.Stand;
using Npgsql;

namespace MiGO.Schedule.ReadProbe;

internal static partial class JoinedDurableSessionProof
{
    // Dedicated child. No bootstrap, writer, revoker or administrator connection.
    internal static async Task<int> RunRestoredProfilesAsync(string path)
    {
        var socket = StandSocket.Find(path);
        if (socket is null || !Console.IsInputRedirected)
            return 2;
        var passwords = new string[3];
        for (int i = 0; i < passwords.Length; i++)
        {
            var password = await Console.In.ReadLineAsync();
            if (!StandSocket.IsPassword(password))
                return 2;
            passwords[i] = password!;
        }
        if (await Console.In.ReadLineAsync() is not null || passwords.Distinct().Count() != 3)
            return 2;

        const string resolverRole = "migo_probe_resolver";
        const string clientRole = "migo_d2_client_reader";
        const string coachRole = "migo_d2_coach_reader";
        var stage = "connections";
        try
        {
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(20));
            var ct = deadline.Token;
            await using var resolver = PersistentBookingMoveProof.Source(socket, resolverRole, passwords[0]);
            await using var clients = PersistentBookingMoveProof.Source(socket, clientRole, passwords[1], proveNoReset: true);
            await using var coaches = PersistentBookingMoveProof.Source(socket, coachRole, passwords[2], proveNoReset: true);
            var routePid = await RoutePidAsync();
            var clientPid = await CleanAsync(clients, socket.Run, clientRole, ct);
            var coachPid = await CleanAsync(coaches, socket.Run, coachRole, ct);
            Require(new[] { routePid, clientPid, coachPid }.Distinct().Count() == 3, "Separate profile connections required.");

            var client = new PostgresVenueBookingRead(resolver, clients, VenueSessionAuthority.Durable);
            var coach = new PostgresVenueBookingRead(resolver, coaches, VenueSessionAuthority.Durable);
            var clientA = Profile(A, 9, 19);
            var clientB = Profile(B, 9, 29);
            var coachA = Profile(A, 10, 20);
            var coachB = Profile(B, 10, 30);
            var secondB = Profile(B, 11, 31);
            var lesson = Id("40000000", 1);
            var day = new DateTimeOffset(2030, 1, 2, 0, 0, 0, TimeSpan.Zero);
            var period = new ScheduleWindow(day, day.AddDays(1));
            var denied = new BookingObjectRead(ScopedReadStatus.Unavailable);

            stage = "client";
            await OwnAsync(clientA);
            await DenyClientAsync(clientA, A2);
            await DenyClientAsync(clientA with { RegisteredPublicId = "fixture-b" }, A1);
            await DenyClientAsync(clientA with { Session = new(clientB.Session.SessionId, clientA.Session.Scope) }, A1);
            await DenyClientAsync(coachA, A1);
            await OwnAsync(clientB);
            await OwnAsync(clientA);
            Console.WriteLine("Joined session D2: restored client reads A1 and B1 at distinct times after reissue, A2 and mismatched contexts denied.");

            stage = "coach";
            await AssignedAsync();
            await DenyCoachAsync(coachA, A2);
            await DenyCoachAsync(clientA, A1);
            await DenyCoachAsync(coachB, A1);
            await DenyCoachAsync(secondB, A1);
            await AssignedAsync();
            Console.WriteLine("Joined session D2: restored coach reads A1 only, A2 and both revoked B1 assignments denied.");

            stage = "cleanup";
            Require(await RoutePidAsync() == routePid &&
                    await CleanAsync(clients, socket.Run, clientRole, ct) == clientPid &&
                    await CleanAsync(coaches, socket.Run, coachRole, ct) == coachPid,
                "Unverified profile reuse.");
            Console.WriteLine("Joined session D2: restored profile pools remain distinct and clean after A to B to A reuse.");
            return 0;

            async Task<int> RoutePidAsync()
            {
                await using var c = await resolver.OpenConnectionAsync(ct);
                await PersistentBookingMoveProof.IdentityAsync(c, socket.Run, resolverRole, ct);
                return c.ProcessID;
            }

            async Task OwnAsync(VerifiedVenueCalendarContext context)
            {
                var expected = ExpectedRow(context.Session.Scope.TenantId, A1);
                var page = await client.ReadOwnListObservedAsync(context, A1, period, 2, null, null, ct);
                Require(Matches(page, expected) &&
                        await client.ReadOwnAsync(context, A1, Booking, ct) == new BookingObjectRead(ScopedReadStatus.Found, expected) &&
                        await client.ReadOwnAsync(context, A1, lesson, ct) == denied,
                    "Unexpected client result.");
                Require(await CleanAsync(clients, socket.Run, clientRole, ct) == clientPid, "Client reuse failed.");
            }

            async Task AssignedAsync()
            {
                var expected = ExpectedRow(A, A1) with { Id = lesson };
                var page = await coach.ReadCoachListObservedAsync(coachA, A1, period, 2, null, null, ct);
                Require(Matches(page, expected) &&
                        await coach.ReadCoachAsync(coachA, A1, lesson, ct) == new BookingObjectRead(ScopedReadStatus.Found, expected) &&
                        await coach.ReadCoachAsync(coachA, A1, Booking, ct) == denied,
                    "Unexpected coach result.");
                Require(await CleanAsync(coaches, socket.Run, coachRole, ct) == coachPid, "Coach reuse failed.");
            }

            async Task DenyClientAsync(VerifiedVenueCalendarContext context, Guid venue)
            {
                var page = await client.ReadOwnListObservedAsync(context, venue, period, 2, null, null, ct);
                Require(Rejected(page) && await client.ReadOwnAsync(context, venue, Booking, ct) == denied,
                    "Unexpected client access.");
                Require(await CleanAsync(clients, socket.Run, clientRole, ct) == clientPid, "Client scope remained.");
            }

            async Task DenyCoachAsync(VerifiedVenueCalendarContext context, Guid venue)
            {
                var page = await coach.ReadCoachListObservedAsync(context, venue, period, 2, null, null, ct);
                Require(Rejected(page) && await coach.ReadCoachAsync(context, venue, lesson, ct) == denied,
                    "Unexpected coach access.");
                Require(await CleanAsync(coaches, socket.Run, coachRole, ct) == coachPid, "Coach scope remained.");
            }
        }
        catch (Exception error) when (error is NpgsqlException or InvalidOperationException or TimeoutException or OperationCanceledException)
        {
            Console.Error.WriteLine($"D2 restored profile failure: {stage}");
            return 1;
        }

        static VerifiedVenueCalendarContext Profile(Guid tenant, int account, int session) =>
            new(tenant == A ? "fixture-a" : "fixture-b", new(Id("50000000", session), new(tenant, Id("30000000", account))));

        static bool Matches(ObservedBookingRead<VenueCalendarList> page, BookingReadRow expected) =>
            page is { Phase: PostgresReadPhase.FinalMatched, Response: { Status: ScopedReadStatus.Found,
                Rows: [var row], Next: null } } && row == expected;

        // A timeout or storage error is not proof of denial.
        static bool Rejected(ObservedBookingRead<VenueCalendarList> page) =>
            page.Phase == PostgresReadPhase.NoFinalCheck && Denied(page.Response);
    }
}
