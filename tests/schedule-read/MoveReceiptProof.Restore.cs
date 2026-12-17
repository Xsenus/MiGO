using MiGO.Api.Modules.Access;
using MiGO.Stand;
using Npgsql;

namespace MiGO.Schedule.ReadProbe;

internal static partial class MoveReceiptProof
{
    internal static async Task<int> RunRestoreAsync(string path)
    {
        var socket = StandSocket.Find(path);
        if (socket is null || !Console.IsInputRedirected)
            return 2;
        var credentials = new string?[4];
        for (var i = 0; i < credentials.Length; i++)
        {
            credentials[i] = await Console.In.ReadLineAsync();
            if (!StandSocket.IsPassword(credentials[i]))
                return 2;
        }

        try
        {
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(16));
            var ct = deadline.Token;
            await using var resolver = PersistentBookingMoveProof.Source(socket, "migo_probe_resolver", credentials[0]!);
            await using var reader = PersistentBookingMoveProof.Source(socket, "migo_c1_reader", credentials[1]!, proveNoReset: true);
            await using var writer = PersistentBookingMoveProof.Source(socket, "migo_c2_writer", credentials[2]!, proveNoReset: true);
            await using var observation = PersistentBookingMoveProof.Source(socket, "migo_bootstrap", credentials[3]!);
            await using var observer = await observation.OpenConnectionAsync(ct);
            await PersistentBookingMoveProof.IdentityAsync(observer, socket.Run, "migo_bootstrap", ct);
            var pids = new HashSet<int> { observer.ProcessID };
            await using (var c = await resolver.OpenConnectionAsync(ct))
            {
                await PersistentBookingMoveProof.IdentityAsync(c, socket.Run, "migo_probe_resolver", ct);
                Require(pids.Add(c.ProcessID), "Resolver не получил отдельный backend.");
                await RequirePermissionDeniedAsync(c, "SELECT tenant_id FROM migo_resolver_private.route_key", ct);
                await RequirePermissionDeniedAsync(c, "SELECT tenant_id FROM migo_c3_receipt.move_receipt", ct);
            }
            await using (var c = await reader.OpenConnectionAsync(ct))
            {
                await PersistentBookingMoveProof.IdentityAsync(c, socket.Run, "migo_c1_reader", ct);
                Require(pids.Add(c.ProcessID), "Reader не получил отдельный backend.");
                await RequirePermissionDeniedAsync(c, "UPDATE migo_c1_read.booking SET item_id=item_id", ct);
            }
            var writerPid = await PersistentBookingMoveProof.CleanWriterAsync(writer, socket.Run, ct);
            Require(pids.Add(writerPid), "Writer не получил отдельный backend.");
            await VerifyRestoredScopeAsync(writer, writerPid, ct);

            var effects = new StandEfBookingCas(collectEvidence: true);
            var read = new PostgresVenueBookingRead(resolver, reader, VenueSessionAuthority.LegacyFixture);
            var move = new PostgresVenueBookingMove(resolver, writer, effects, VenueSessionAuthority.LegacyFixture);
            var a = Context("fixture-a", A, Other, 8);
            var a2Reader = Context("fixture-a", A, Guid.Parse("30000000-0000-0000-0000-000000000002"), 4);
            var revoked = Context("fixture-a", A, Account, 9);
            var b = Context("fixture-b", B, Account, 9);
            var knownB = new VenueBookingMoveCommand(V1, Booking, B1New, 3, "fixture-ef-b");
            var knownReceipt = new VenueBookingMoveReceipt(Booking, B1New, 4);
            var a1 = await StateAsync(observer, A, V1, ct);
            var a2 = await StateAsync(observer, A, V2, ct);
            var b1 = await StateAsync(observer, B, V1, ct);
            Require(a1 is { BookingRevision: 3, Receipts: 2 } && a1.Item == A1Old &&
                    a2 is { BookingRevision: 1, Receipts: 0 } && a2.Item == A2Item &&
                    b1 is { BookingRevision: 4, Receipts: 3 } && b1.Item == B1New,
                "Новый пул не увидел точный исходный снимок C5 после восстановления.");

            await RequireReadAsync(a, V1, 10);
            await RequireReadAsync(a2Reader, V2, 12);
            await RequireReadAsync(b, V1, 14);
            await RequireReadAsync(a, V2, null);
            await RequireReadAsync(a with { RegisteredPublicId = "fixture-b" }, V1, null);
            await RequireReadAsync(revoked, V1, null);
            var knownA = new VenueBookingMoveCommand(V1, Booking, A1New, 1, Key);
            Expect(await move.ReconcileObservedAsync(revoked, knownA, ct),
                VenueBookingMoveStatus.Unavailable, VenueBookingMovePhase.FirstAccessDenied);
            Expect(await move.MoveObservedAsync(a, new(V2, Booking, A2Item, 1, "fixture-restore-venue-denied"), ct),
                VenueBookingMoveStatus.Unavailable, VenueBookingMovePhase.FirstAccessDenied);
            Expect(await move.ReconcileObservedAsync(b, knownB, ct),
                VenueBookingMoveStatus.Committed, VenueBookingMovePhase.Reconciled, knownReceipt);
            Expect(await move.MoveObservedAsync(b, knownB, ct),
                VenueBookingMoveStatus.Committed, VenueBookingMovePhase.Replayed, knownReceipt);
            Require(effects.Started == 0, "Read-only сверка, replay или отказ дошли до EF UPDATE.");
            await CheckStateAsync(b1);

            var next = new VenueBookingMoveCommand(V1, Booking, B1Old, 4, "fixture-restore-b");
            var nextReceipt = new VenueBookingMoveReceipt(Booking, B1Old, 5);
            var observed = false;
            Expect(await move.MoveObservedAsync(b, next, ct, async (raw, _) =>
            {
                Require(!observed && effects.LastEvidence is { Affected: 1 } ef && ef.Server == raw && raw.BackendPid == writerPid,
                    "C6 после restore не показал один EF CAS и raw claim в том же настоящем XID.");
                observed = true;
                await CheckStateAsync(b1);
            }), VenueBookingMoveStatus.Committed, VenueBookingMovePhase.Committed, nextReceipt);
            Expect(await move.ReconcileObservedAsync(b, next, ct),
                VenueBookingMoveStatus.Committed, VenueBookingMovePhase.Reconciled, nextReceipt);
            Require(observed && effects.Started == 1 &&
                    await PersistentBookingMoveProof.CleanWriterAsync(writer, socket.Run, ct) == writerPid,
                "Новая команда или read-only сверка не сохранили ровно одно изменение и чистый физический backend.");
            await CheckStateAsync(Applied(b1, B1Old));
            Console.WriteLine("Persistent receipt 105-05C6: restored roles and joined path; matching A1/A2/B IDs, " +
                "absent/foreign scope and saved revocation denied, foreign receipt INSERT rejected with 42501; " +
                "restored receipt without replay DML, one new EF effect.");
            return 0;

            async Task RequireReadAsync(VerifiedVenueCalendarContext context, Guid venue, int? startHour)
            {
                var result = await read.ReadObservedAsync(context, venue, Booking, ct);
                Require(startHour is int hour
                    ? result.Phase == PostgresReadPhase.FinalMatched && result.Response.Status == ScopedReadStatus.Found &&
                      result.Response.Row is { } row && row.Id == Booking && row.Window.Start.Hour == hour
                    : result.Phase == PostgresReadPhase.NoFinalCheck && result.Response.Status == ScopedReadStatus.Unavailable &&
                      result.Response.Row is null, "Точная область joined read после restore не подтверждена.");
            }

            async Task CheckStateAsync(Snapshot expectedB)
            {
                Require(await StateAsync(observer, A, V1, ct) == a1 && await StateAsync(observer, A, V2, ct) == a2 &&
                        await StateAsync(observer, B, V1, ct) == expectedB,
                    "Независимый восстановленный снимок A1/A2/B не совпал.");
            }
        }
        catch (PostgresException error)
        {
            Console.Error.WriteLine($"Persistent receipt: неожиданный SQLSTATE {error.SqlState}.");
            return 1;
        }
        catch (Exception error) when (error is NpgsqlException or InvalidOperationException or
                                      TimeoutException or OperationCanceledException)
        {
            Console.Error.WriteLine($"Persistent receipt: {(error is ProofFailure failure ? failure.Message : error.GetType().Name)}.");
            return 1;
        }
    }

    private static async Task RequirePermissionDeniedAsync(NpgsqlConnection c, string sql, CancellationToken ct)
    {
        await using var q = new NpgsqlCommand(sql, c);
        await RequirePermissionDeniedAsync(q, ct);
    }

    private static async Task RequirePermissionDeniedAsync(NpgsqlCommand q, CancellationToken ct)
    {
        try
        {
            await q.ExecuteNonQueryAsync(ct);
        }
        catch (PostgresException error) when (error.SqlState == "42501")
        {
            return;
        }
        throw new ProofFailure("Ограниченный LOGIN после восстановления не показал настоящий SQLSTATE 42501.");
    }

    private static async Task VerifyRestoredScopeAsync(NpgsqlDataSource writer, int writerPid, CancellationToken ct)
    {
        await using var c = await writer.OpenConnectionAsync(ct);
        Require(c.ProcessID == writerPid, "Нужен тот же writer backend для no-context/foreign scope.");
        await RequirePermissionDeniedAsync(c, "SET ROLE migo_owner", ct);
        await RequirePermissionDeniedAsync(c, "CREATE SCHEMA c6_disallowed", ct);

        foreach (var scope in new Guid?[] { null, B })
        {
            await using var tx = await c.BeginTransactionAsync(ct);
            if (scope is { } tenant)
                Require(await PostgresVenueAuthority.BindTenantAsync(c, tx, tenant, ct), "Тестовый B scope не установлен.");
            await using var select = new NpgsqlCommand("""
                SELECT NOT EXISTS (SELECT FROM migo_c1_read.booking WHERE tenant_id=@a)
                   AND NOT EXISTS (SELECT FROM migo_c3_receipt.move_receipt)
                   AND EXISTS (SELECT FROM migo_c1_read.booking WHERE tenant_id=@b)=@bound
                """, c, tx);
            select.Parameters.AddWithValue("a", A);
            select.Parameters.AddWithValue("b", B);
            select.Parameters.AddWithValue("bound", scope is not null);
            Require(await select.ExecuteScalarAsync(ct) is true, "No-context/foreign read не изолирован после restore.");

            // Обычная отрицательная проба SQL ACL/RLS, не запасной DML путь команды Move.
            await using var update = new NpgsqlCommand("""
                UPDATE migo_c1_read.booking SET item_id=item_id WHERE tenant_id=@a AND venue_id=@venue AND id=@booking
                """, c, tx);
            update.Parameters.AddWithValue("a", A);
            update.Parameters.AddWithValue("venue", V1);
            update.Parameters.AddWithValue("booking", Booking);
            Require(await update.ExecuteNonQueryAsync(ct) == 0, "No-context/foreign SQL изменил чужую строку.");
            await tx.RollbackAsync(ct);
        }

        // Правильные tenant/venue, но другая существующая membership в B. Это именно WITH CHECK, не 23503.
        await using var claim = await c.BeginTransactionAsync(ct);
        Require(await PostgresVenueAuthority.BindTenantAsync(c, claim, B, ct), "Нет B scope для проверки receipt.");
        var foreign = Guid.Parse("30000000-0000-0000-0000-000000000001");
        await using (var bind = new NpgsqlCommand("""
            SELECT set_config('migo.c3_principal_id', @own, true), set_config('migo.c3_venue_id', @venue, true),
                   EXISTS (SELECT FROM migo_c1_read.membership WHERE tenant_id=@tenant AND account_id=@foreign AND active)
            """, c, claim))
        {
            bind.Parameters.AddWithValue("own", Account.ToString("D"));
            bind.Parameters.AddWithValue("venue", V1.ToString("D"));
            bind.Parameters.AddWithValue("tenant", B);
            bind.Parameters.AddWithValue("foreign", foreign);
            await using var row = await bind.ExecuteReaderAsync(ct);
            Require(await row.ReadAsync(ct) && row.GetBoolean(2), "Чужой fixture principal должен существовать внутри B.");
        }
        await using (var denied = new NpgsqlCommand("""
            INSERT INTO migo_c3_receipt.move_receipt
                (tenant_id,principal_id,operation,command_key,venue_id,fingerprint,booking_id,item_id,resulting_revision)
            VALUES (@tenant,@foreign,'move_booking_item','fixture-c6-denied-principal',@venue,
                    decode(repeat('aa',32),'hex'),@booking,@item,5)
            """, c, claim))
        {
            denied.Parameters.AddWithValue("tenant", B);
            denied.Parameters.AddWithValue("foreign", foreign);
            denied.Parameters.AddWithValue("venue", V1);
            denied.Parameters.AddWithValue("booking", Booking);
            denied.Parameters.AddWithValue("item", B1Old);
            await RequirePermissionDeniedAsync(denied, ct);
        }
        await claim.RollbackAsync(ct);
    }
}
