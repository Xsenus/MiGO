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

            int matching = 0, empty = 0;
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
            await CheckRevokedAsync(coachB, 10);
            await CheckRevokedAsync(secondB, 11);
            await AssignedAsync();
            Console.WriteLine("Joined session D2: restored coach reads A1 only, A2 and both revoked B1 grants denied.");
            Console.WriteLine("Joined session D2: both B1 coach sessions remain current around denial, no visible grants, assignments or bookings.");

            Require(matching == 10 && empty == 10, "Incomplete restored windows.");
            Console.WriteLine("Joined session D2: restored client A1/B1/A1 and coach A1/A1 verified 20 half-open 1 us windows, 10 matching and 10 empty.");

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

            async Task CheckWindowsAsync(BookingReadRow expected, bool forCoach,
                Func<ScheduleWindow, ValueTask<ObservedBookingRead<VenueCalendarList>>> read)
            {
                stage = forCoach ? "coach-window" : "client-window";
                // Use local offsets on the wire-facing side, but compare the full original UTC row.
                var offset = TimeSpan.FromMinutes(forCoach ? -210 : 330);
                var start = expected.Window.Start.ToOffset(offset);
                var end = expected.Window.End.ToOffset(offset);
                await CheckAsync(new(start.AddMicroseconds(-1), start), false);
                await CheckAsync(new(start, start.AddMicroseconds(1)), true);
                await CheckAsync(new(end.AddMicroseconds(-1), end), true);
                await CheckAsync(new(end, end.AddMicroseconds(1)), false);
                stage = forCoach ? "coach" : "client";

                async Task CheckAsync(ScheduleWindow window, bool included)
                {
                    var page = await read(window);
                    if (included)
                    {
                        Require(Matches(page, expected), "Expected full booking in intersecting window.");
                        matching++;
                    }
                    else
                    {
                        Require(page is { Phase: PostgresReadPhase.FinalMatched,
                            Response: { Status: ScopedReadStatus.Found, Rows: [], Next: null } },
                            "Expected an authorized empty page in adjacent window.");
                        empty++;
                    }
                }
            }

            async Task OwnAsync(VerifiedVenueCalendarContext context)
            {
                var expected = ExpectedRow(context.Session.Scope.TenantId, A1);
                var page = await client.ReadOwnListObservedAsync(context, A1, period, 2, null, null, ct);
                Require(Matches(page, expected) &&
                        await client.ReadOwnAsync(context, A1, Booking, ct) == new BookingObjectRead(ScopedReadStatus.Found, expected) &&
                        await client.ReadOwnAsync(context, A1, lesson, ct) == denied,
                    "Unexpected client result.");
                await CheckWindowsAsync(expected, false, range =>
                    client.ReadOwnListObservedAsync(context, A1, range, 2, null, null, ct));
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
                await CheckWindowsAsync(expected, true, range =>
                    coach.ReadCoachListObservedAsync(coachA, A1, range, 2, null, null, ct));
                Require(await CleanAsync(coaches, socket.Run, coachRole, ct) == coachPid, "Coach reuse failed.");
                await CheckCoachScopeAsync(coachA, 10, 1);
            }

            async Task CheckRevokedAsync(VerifiedVenueCalendarContext context, int admission)
            {
                await CheckCoachScopeAsync(context, admission, 0);
                await DenyCoachAsync(context, A1);
                await CheckCoachScopeAsync(context, admission, 0);
            }

            // An absent or expired session could otherwise account for both denials.
            // Count all rows visible to the reader, without an application-side venue filter.
            async Task CheckCoachScopeAsync(VerifiedVenueCalendarContext context, int admission, long visible)
            {
                stage = "coach-scope";
                var session = context.Session;
                await using var c = await coaches.OpenConnectionAsync(ct);
                Require(c.ProcessID == coachPid, "Changed coach connection.");
                await using var tx = await c.BeginTransactionAsync(ct);
                await using (var readOnly = new NpgsqlCommand("SET TRANSACTION READ ONLY", c, tx))
                    await readOnly.ExecuteNonQueryAsync(ct);
                Require(await PostgresVenueAuthority.BindAccessScopeAsync(c, tx, session.Scope,
                    VenueSessionAuthority.Durable, ct), "Coach scope unavailable.");
                await using (var bind = new NpgsqlCommand("SELECT pg_catalog.set_config('migo.d2_session_id', @id, true)", c, tx))
                {
                    var id = session.SessionId.ToString("D");
                    bind.Parameters.AddWithValue("id", id);
                    Require(await bind.ExecuteScalarAsync(ct) is string bound && bound == id, "Coach session unavailable.");
                }

                await using var query = new NpgsqlCommand("WITH live AS (" + PostgresVerifiedSessionStore.CurrentRowsSql + ") " + """
                    SELECT count(*) = 1 AND bool_and(t.enabled AND live.admission_id = @admission)
                        AND (SELECT count(grant_id) FROM migo_d2_scope.coach_admission) = @visible
                        AND (SELECT count(id) FROM migo_d2_scope.booking_coach) = @visible
                        AND (SELECT count(id) FROM migo_c1_read.booking) = @visible
                    FROM live JOIN migo_c1_read.tenant_state t USING (tenant_id)
                    """, c, tx);
                query.Parameters.AddWithValue("tenant", session.Scope.TenantId);
                query.Parameters.AddWithValue("subject", session.Scope.AccountId);
                query.Parameters.AddWithValue("session", session.SessionId);
                query.Parameters.AddWithValue("admission", Id("70000000", admission));
                query.Parameters.AddWithValue("visible", visible);
                Require(await query.ExecuteScalarAsync(ct) is true, "Unverified session or visible rows.");
                await tx.RollbackAsync(ct);
                await RequireCleanScopeAsync(c, null, ct);
                stage = "coach";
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
