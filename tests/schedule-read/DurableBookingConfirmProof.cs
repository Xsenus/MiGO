using MiGO.Api.Modules.Access;
using MiGO.Api.Modules.Booking;
using MiGO.Stand;
using Npgsql;

namespace MiGO.Schedule.ReadProbe;

internal static partial class DurableBookingConfirmProof
{
    private static readonly Guid A = Id('1', 1), B = Id('1', 2), A1 = Id('2', 1), A2 = Id('2', 2);
    private static readonly Guid Account = Id('3', 6), ASession = Id('5', 6), BSession = Id('5', 16),
        Original = Id('7', 6), ResourceCourt1 = Id('3', 1), ResourceCourt2 = Id('3', 2), ResourceCoach = Id('3', 3);
    private static readonly DateTimeOffset Day = new(2042, 2, 6, 0, 0, 0, TimeSpan.Zero);

    // A separate invocation gets neither the prior result nor control/observer access.
    internal static async Task<int> LookupAfterExitAsync(string path)
    {
        var socket = StandSocket.Find(path);
        if (socket is null || !Console.IsInputRedirected || !Console.IsOutputRedirected)
            return 2;
        var resolverPassword = await Console.In.ReadLineAsync();
        var writerPassword = await Console.In.ReadLineAsync();
        if (!StandSocket.IsPassword(resolverPassword) || !StandSocket.IsPassword(writerPassword) ||
            await Console.In.ReadLineAsync() is not null)
            return 2;
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            var ct = timeout.Token;
            await using var resolver = PersistentBookingMoveProof.Source(socket, "migo_probe_resolver", resolverPassword!);
            await using var writer = PersistentBookingMoveProof.Source(socket, "migo_d4_writer", writerPassword!, proveNoReset:true);
            var pid = await CleanAsync(writer, socket.Run, ct);
            IBookingConfirmationLookup lookup =
                new PostgresBookingConfirm(resolver, writer, ConfirmAvailabilityMode.D4FixtureOnly);
            var live = Scope(B, BSession);
            var original = At(A1, ResourceCourt1, 10, "fixture-d4-shared-key", pair:true);
            if (await lookup.LookupAsync(live, original, ct) is not
                { Status: ConfirmationLookupStatus.Confirmed, Receipt: { } recovered })
                return 1;
            await RecoverOverHttpAsync(lookup, live, Scope(A, ASession), original, recovered, ct);
            if (await CleanAsync(writer, socket.Run, ct) != pid)
                return 1;

            // Private pipe to the Python observer only. No identifiers in HTTP or the CI log.
            Console.WriteLine($"{recovered.Venue:D} {recovered.Booking:D} {recovered.Snapshot:D}");
            return 0;
        }
        catch (Exception error) when (error is NpgsqlException or TimeoutException or InvalidOperationException
                                      or OperationCanceledException or IOException or System.Net.Sockets.SocketException
                                      or HttpRequestException)
        {
            return 1;
        }
    }

    internal static async Task<int> RunAsync(string path)
    {
        var socket = StandSocket.Find(path);
        if (socket is null || !Console.IsInputRedirected)
            return 2;
        var passwords = new string[4];
        for (int i=0; i<passwords.Length; i++)
        {
            var read = await Console.In.ReadLineAsync();
            if (!StandSocket.IsPassword(read))
                return 2;
            passwords[i] = read!;
        }

        var stage = "раздельные backend";
        try
        {
            using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(22));
            var ct = limit.Token;
            await using var resolver = PersistentBookingMoveProof.Source(socket,"migo_probe_resolver",passwords[0]);
            await using var left = PersistentBookingMoveProof.Source(socket,"migo_d4_writer",passwords[1],proveNoReset:true);
            await using var right = PersistentBookingMoveProof.Source(socket,"migo_d4_writer",passwords[1],proveNoReset:true);
            await using var revokeSource = PersistentBookingMoveProof.Source(socket,"migo_d2_revoker_a",passwords[2]);
            await using var admin = PersistentBookingMoveProof.Source(socket,"migo_bootstrap",passwords[3],maxPool:2);
            await using var observe = await admin.OpenConnectionAsync(ct);
            await using var act = await admin.OpenConnectionAsync(ct);
            await using var revoker = await revokeSource.OpenConnectionAsync(ct);
            var leftPid = await CleanAsync(left,socket.Run,ct);
            var rightPid = await CleanAsync(right,socket.Run,ct);
            await PersistentBookingMoveProof.IdentityAsync(observe,socket.Run,"migo_bootstrap",ct);
            await PersistentBookingMoveProof.IdentityAsync(act,socket.Run,"migo_bootstrap",ct);
            await PersistentBookingMoveProof.IdentityAsync(revoker,socket.Run,"migo_d2_revoker_a",ct);
            Require(new[] {leftPid,rightPid,observe.ProcessID,act.ProcessID,revoker.ProcessID}.Distinct().Count()==5,
                "Нужны независимые PostgreSQL PID двух writer, revoker и наблюдения.");
            var confirm = new PostgresBookingConfirm(resolver,left,ConfirmAvailabilityMode.D4FixtureOnly);
            var contender = new PostgresBookingConfirm(resolver,right,ConfirmAvailabilityMode.D4FixtureOnly);
            var a = Scope(A,ASession);
            var b = Scope(B,BSession);
            var first = At(A1,ResourceCourt1,10,"fixture-d4-shared-key",pair:true);
            var empty = new Counts(0,0,0,0,0,0,0);

            stage = "D2 Move/View не выдают Confirm";
            await DeniedAsync(confirm,a,first,ConfirmBookingPhase.FirstAccessDenied);
            await DeniedAsync(confirm,a,At(A2,ResourceCourt2,10,"fixture-d4-view",false),ConfirmBookingPhase.FirstAccessDenied);
            await DeniedAsync(confirm,a with { RegisteredPublicId = "fixture-b" },first,ConfirmBookingPhase.NoAccess);
            await GrantAsync(act,A,A1,ct);
            await DeniedAsync(confirm,Scope(A,Id('5',99)),first,ConfirmBookingPhase.FirstAccessDenied);
            Require(await SnapshotAsync(observe,ct)==empty,"Неподтверждённый D2 вход или отсутствие Confirm grant изменили книгу/receipt.");

            stage = "конкурентный ключ и PG XID";
            var ready = new TaskCompletionSource<ConfirmPendingAttempt>(TaskCreationOptions.RunContinuationsAsynchronously);
            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var starting = confirm.ConfirmObservedAsync(a,first,ct,async (attempt,token) =>
            {
                ready.SetResult(attempt);
                await release.Task.WaitAsync(token);
            }).AsTask();
            ConfirmBookingReceipt existing;
            try
            {
                Require(await Task.WhenAny(ready.Task,starting).WaitAsync(ct)==ready.Task &&
                        (await ready.Task).BackendPid==leftPid, "Нет pending D3+receipt на writer lease.");
                var retry = contender.ConfirmObservedAsync(a,first,ct).AsTask();
                await WaitLockAsync(observe,rightPid,leftPid,184161052,retry,ct);
                Require(await SnapshotAsync(observe,ct)==empty,"Незавершённая бронь, квитанция, аудит или событие видны извне.");
                release.SetResult();
                var won=await starting;
                var repeated=await retry;
                Require(won is { Phase: ConfirmBookingPhase.Committed,Result.Receipt:not null } &&
                        repeated.Phase==ConfirmBookingPhase.Replayed && repeated.Result==won.Result,
                    "Две конкурирующие команды должны вернуть один exact durable result.");
                existing=won.Result.Receipt!.Value;
            }
            finally
            {
                release.TrySetResult();
            }
            await CheckExactAsync(observe,A,existing,first,ct);
            var saved = new Counts(1,1,2,2,1,1,1);
            Require(await SnapshotAsync(observe,ct)==saved,"В конкуренции появился не один book/snapshot/receipt.");
            await using (var writesForbidden = await act.BeginTransactionAsync(ct))
            {
                // Этот SHARE lock позволяет SELECT, но блокирует даже попытку INSERT ... DO NOTHING.
                await using var guard = new NpgsqlCommand("""
                    LOCK TABLE migo_booking.booking,migo_booking.booking_snapshot,migo_booking.snapshot_requirement,
                        migo_booking.allocation,migo_d4_confirm.receipt IN SHARE MODE
                    """,act,writesForbidden);
                await guard.ExecuteNonQueryAsync(ct);
                // Hold both resource keys. Invalid new intervals must not even wait on these locks.
                await PostgresLedgerInsert.LockAsync(act,writesForbidden,A,[ResourceCourt1,ResourceCoach],ct);
                var edge = DateTimeOffset.MinValue.AddSeconds(180);
                var invalid = first with { Start=edge, End=edge.AddHours(1), Key="fixture-d4-padding",
                    Coach=new ConfirmResource(ResourceCoach,180,240) };
                await DeniedAsync(confirm,a,invalid,ConfirmBookingPhase.AvailabilityRejected);
                await DeniedAsync(confirm,a,invalid with { Key=first.Key },ConfirmBookingPhase.ReceiptMismatch);
                Require(await confirm.ReconcileAsync(a,invalid,ct) is { Phase:ConfirmBookingPhase.MissingReceipt,
                        Result.Status:ConfirmBookingStatus.Indeterminate,Result.Receipt:null },
                    "Сверка отсутствующей квитанции не должна начинать выделение ресурсов.");
                var equivalent = first with { Start=first.Start.ToOffset(TimeSpan.FromHours(7)),
                                              End=first.End.ToOffset(TimeSpan.FromHours(-4)) };
                Require(await contender.ConfirmObservedAsync(a,equivalent,ct) is { Phase:ConfirmBookingPhase.Replayed } replay
                        && replay.Result.Receipt==existing &&
                        await confirm.ReconcileAsync(a,first,ct) is { Phase:ConfirmBookingPhase.Reconciled } readOnly
                        && readOnly.Result.Receipt==existing,
                    "Replay того же UTC намерения или read-only reconcile предприняли запись/сменили точный результат.");
                var different = first with { Court=first.Court with { After=first.Court.After+1 } };
                await DeniedAsync(contender,a,different,ConfirmBookingPhase.ReceiptMismatch);
                var subMicro = first with { Start=first.Start.AddTicks(1) };
                await DeniedAsync(confirm,a,subMicro,ConfirmBookingPhase.NoAccess);
                await writesForbidden.CommitAsync(ct);
            }
            Require(await SnapshotAsync(observe,ct)==saved,"Replay/сверка создали второй эффект.");
            Console.WriteLine("Confirm D4: exact D2+Confirm permission, same-key real tenant wait, one D3 pair+receipt+audit+outbox; " +
                "invalid pair rejected before resource locks; canonical UTC replay and read-only reconciliation under no-INSERT locks, changed intent denied.");

            stage = "A2, межплощадочный тренер и скрытый ключ";
            await GrantAsync(act,A,A2,ct);
            await DeniedAsync(confirm,a,first with { Venue=A2,Court=new(ResourceCourt2,0,0) },ConfirmBookingPhase.ReceiptMismatch);
            var coachConflict = At(A2,ResourceCourt2,10,"fixture-d4-second-resource",pair:true);
            Require(await contender.ConfirmObservedAsync(a,coachConflict,ct) is
                    { Phase:ConfirmBookingPhase.BusyAfterCourt,Result.Status:ConfirmBookingStatus.Busy,Result.Receipt:null } &&
                    await SnapshotAsync(observe,ct)==saved,
                "Общий тренер должен отклонить именно вторую запись и откатить root, snapshot, allocations и claim receipt.");
            Require(await contender.ReconcileAsync(a,coachConflict,ct) is
                    { Phase:ConfirmBookingPhase.MissingReceipt,Result.Status:ConfirmBookingStatus.Indeterminate,Result.Receipt:null },
                "У rollback нет durable success, это не terminal Busy и не разрешение повторить.");
            var a2 = At(A2,ResourceCourt2,10,"fixture-d4-court-only",pair:false);
            var onlyCourt = await confirm.ConfirmObservedAsync(a,a2,ct);
            Require(onlyCourt is { Phase:ConfirmBookingPhase.Committed,Result.Receipt:not null },
                "Явное A2 Confirm право независимо от старого Move: корт должен освободиться после отката пары.");
            var two = new Counts(2,2,3,3,2,2,2);
            Require(await SnapshotAsync(observe,ct)==two,"Неверный комплект после court-only.");
            await RevokePermitAsync(act,A,A2,ct);
            await DeniedAsync(confirm,a,a2,ConfirmBookingPhase.FirstAccessDenied);
            Require(await confirm.ReconcileAsync(a,a2,ct) is
                    { Phase:ConfirmBookingPhase.FirstAccessDenied,Result.Status:ConfirmBookingStatus.Unavailable,Result.Receipt:null },
                    "Отозванное отдельное право не должно видеть прежний A2 receipt.");

            stage = "expiry после resource wait и после полного D3+receipt";
            var waiting = At(A1,ResourceCourt1,16,"fixture-d4-expired-while-lock",pair:true);
            var shortWait = Id('5',81);
            var waitExpiry = await IssueShortSessionAsync(act,shortWait,ct);
            await using (var resourcesHeld = await act.BeginTransactionAsync(ct))
            {
                // Отдельный тестовый blocker ресурса, не runtime writer. D4 продолжает брать tenant gate первым.
                await PostgresLedgerInsert.LockAsync(act,resourcesHeld,A,[ResourceCourt1],ct);
                var waited = confirm.ConfirmObservedAsync(Scope(A,shortWait),waiting,ct).AsTask();
                await WaitLockAsync(observe,leftPid,act.ProcessID,184161053,waited,ct);
                await WaitForActualExpiryAsync(observe,waitExpiry,ct);
                await resourcesHeld.CommitAsync(ct);
                Require(await waited is { Phase:ConfirmBookingPhase.PreWriteAccessDenied,Result.Receipt:null } &&
                        await SnapshotAsync(observe,ct)==two,"Свежая проверка после resource lock не остановила DML.");
            }

            var late = At(A1,ResourceCourt1,17,"fixture-d4-expired-before-commit",pair:true);
            var shortLate = Id('5',82);
            var lateExpiry = await IssueShortSessionAsync(act,shortLate,ct);
            var saw = false;
            var denied = await confirm.ConfirmObservedAsync(Scope(A,shortLate),late,ct,async (attempt,token) =>
            {
                Require(!saw && attempt.BackendPid==leftPid && attempt.Xid.Length>0 && await SnapshotAsync(observe,token)==two,
                    "D3 и receipt должны существовать в одном XID и быть невидимы другому backend.");
                saw = true;
                await WaitForActualExpiryAsync(observe,lateExpiry,token);
            });
            Require(saw && denied is { Phase:ConfirmBookingPhase.PostWriteAccessDenied,Result.Receipt:null } &&
                    await SnapshotAsync(observe,ct)==two, "Recheck после DML не откатил весь комплект и резерв ключа.");
            Require(await contender.ReconcileAsync(a,late,ct) is
                { Phase:ConfirmBookingPhase.MissingReceipt,Result.Status:ConfirmBookingStatus.Indeterminate },
                "Позднее истечение не должно оставить receipt.");
            Console.WriteLine("Confirm D4: cross-venue second resource rolls back book/snapshot/requirements/allocations/receipt/audit/outbox; " +
                "real PG expiry after resource lock wait and after all observed writes leaves no effect.");

            stage = "отзыв раньше новой команды и независимый B";
            await using (var revoked = await revoker.BeginTransactionAsync(ct))
            {
                Require(await PostgresVenueAuthority.BindTenantAsync(revoker,revoked,A,ct),"Нет D2 revoker scope.");
                await using var stmt=new NpgsqlCommand("SELECT migo_d2_control.revoke_current('session',@account,@session)",revoker,revoked);
                stmt.Parameters.AddWithValue("account",Account);
                stmt.Parameters.AddWithValue("session",ASession);
                Require(await stmt.ExecuteScalarAsync(ct) is true,"Не выполнен отдельный D2 revoke.");
                var blocked=confirm.ConfirmObservedAsync(a,At(A1,ResourceCourt1,19,"fixture-d4-revoked",true),ct).AsTask();
                await WaitLockAsync(observe,leftPid,revoker.ProcessID,184161052,blocked,ct);
                await revoked.CommitAsync(ct);
                Require(await blocked is { Phase:ConfirmBookingPhase.FirstAccessDenied, Result.Receipt:null },
                    "Команда после упорядоченного отзыва должна остановиться до поиска квитанции.");
            }
            await using (var noReceiptReads=await act.BeginTransactionAsync(ct))
            {
                // Здесь блокирован даже SELECT. Отозванный контекст не должен вообще дойти до lookup ключа.
                await using var stop=new NpgsqlCommand("LOCK TABLE migo_d4_confirm.receipt IN ACCESS EXCLUSIVE MODE",act,noReceiptReads);
                await stop.ExecuteNonQueryAsync(ct);
                await DeniedAsync(contender,a,first,ConfirmBookingPhase.FirstAccessDenied);
                Require(await confirm.ReconcileAsync(a,first,ct) is
                        { Phase:ConfirmBookingPhase.FirstAccessDenied,Result.Status:ConfirmBookingStatus.Unavailable,Result.Receipt:null },
                        "Отозванная D2 сессия не должна обращаться к receipt.");
                await noReceiptReads.CommitAsync(ct);
            }
            Require(await SnapshotAsync(observe,ct)==two,"Отозванная D2 сессия изменила книгу/receipt.");
            await GrantAsync(act,B,A1,ct);
            stage = "B, обрыв HTTP после фактического COMMIT";
            var independent = await LoseReplyAsync(contender, b, first, observe, rightPid, ct);
            Require(independent != existing, "Одинаковый ключ в двух клубах выдал общую квитанцию.");

            stage = "B, сверка после обрыва через новый HTTP host и новые пулы";
            await using var newResolver = PersistentBookingMoveProof.Source(socket, "migo_probe_resolver", passwords[0]);
            await using var newWriter = PersistentBookingMoveProof.Source(socket, "migo_d4_writer", passwords[1], proveNoReset:true);
            var freshPid = await CleanAsync(newWriter, socket.Run, ct);
            Require(freshPid != rightPid && freshPid != leftPid, "Для сверки D4 нужен новый backend.");
            var reopened = new PostgresBookingConfirm(newResolver, newWriter, ConfirmAvailabilityMode.D4FixtureOnly);
            await using (var guard = await act.BeginTransactionAsync(ct))
            {
                await using var fence = new NpgsqlCommand("""
                    LOCK TABLE migo_booking.booking,migo_booking.booking_snapshot,migo_booking.snapshot_requirement,
                        migo_booking.allocation,migo_d4_confirm.receipt,migo_d4_effect.audit_transition,
                        migo_d4_effect.outbox_event IN SHARE MODE
                    """, act, guard);
                await fence.ExecuteNonQueryAsync(ct);
                await RecoverOverHttpAsync(reopened, b, a, first, independent, ct);
                Require(await reopened.ConfirmObservedAsync(b, first, ct) is { Phase: ConfirmBookingPhase.Replayed,
                            Result.Status: ConfirmBookingStatus.Confirmed } replayed && replayed.Result.Receipt == independent,
                    "Явный повтор после сверки D4 должен вернуть прежнюю квитанцию без записи.");
                await guard.CommitAsync(ct);
            }
            await RequireCommittedPairAsync(observe, independent, first, ct);
            Require(await CleanAsync(newWriter, socket.Run, ct) == freshPid, "D4 сверка загрязнила новый backend.");
            Console.WriteLine("Confirm D4: independent COMMIT before TCP RST, native RequestAborted and no HTTP bytes. " +
                "New host and pools, exact B receipt twice under no-write locks, revoked A and wrong venue denied, " +
                "unknown key and changed intent inconclusive, explicit replay preserves all seven tables.");
            Require(await CleanAsync(left,socket.Run,ct)==leftPid && await CleanAsync(right,socket.Run,ct)==rightPid,
                "Новые операции не должны загрязнять физические leases.");
            Console.WriteLine("Confirm D4: explicit Confirm revocation and real D2 session revoke-first deny new calls/replay/reconcile; " +
                "A1/A2/B exact isolation and clean reused writer backends.");
            return 0;

            async Task DeniedAsync(PostgresBookingConfirm api, VerifiedVenueCalendarContext context,
                ConfirmBookingCommand command, ConfirmBookingPhase phase)
            {
                var got = await api.ConfirmObservedAsync(context,command,ct);
                Require(got is { Result.Status:ConfirmBookingStatus.Unavailable,Result.Receipt:null } && got.Phase==phase,
                    $"Неожиданный этап команды: {got.Phase}, ожидался {phase}.");
            }
        }
        catch (Exception error) when (error is NpgsqlException or TimeoutException or InvalidOperationException or OperationCanceledException
                                      or IOException or System.Net.Sockets.SocketException or HttpRequestException)
        {
            var why = error switch
            {
                PostgresException pg => $"SQLSTATE {pg.SqlState}", ProofFailure proof => proof.Message, _ => error.GetType().Name,
            };
            Console.Error.WriteLine($"Booking confirm: {stage}: {why}");
            return 1;
        }
    }

    private static async Task<int> CleanAsync(NpgsqlDataSource source,string run,CancellationToken ct)
    {
        await using var c=await source.OpenConnectionAsync(ct);
        await PersistentBookingMoveProof.IdentityAsync(c,run,"migo_d4_writer",ct);
        await using var q=new NpgsqlCommand("""
            SELECT NULLIF(current_setting('migo.tenant_id',true),'') IS NULL
               AND NULLIF(current_setting('migo.session_subject_id',true),'') IS NULL
               AND NULLIF(current_setting('migo.d4_venue_id',true),'') IS NULL
               AND NOT EXISTS (SELECT FROM migo_d4_confirm.receipt)
               AND NOT EXISTS (SELECT FROM migo_booking.booking)
               AND NOT has_any_column_privilege('migo_c1_read.session','SELECT')
               AND NOT has_any_column_privilege('migo_c1_read.membership','SELECT')
            """,c);
        Require(await q.ExecuteScalarAsync(ct) is true,"Не подтверждены clean raw GUC или запрет legacy ACL.");
        return c.ProcessID;
    }

    private static async Task WaitLockAsync(NpgsqlConnection c,int waiter,int blocker,int lockClass,Task pending,CancellationToken ct)
    {
        using var budget=CancellationTokenSource.CreateLinkedTokenSource(ct);
        budget.CancelAfter(TimeSpan.FromSeconds(2));
        await using var q=new NpgsqlCommand("""
            SELECT @blocker=ANY(pg_catalog.pg_blocking_pids(@waiter))
               AND EXISTS(SELECT FROM pg_catalog.pg_locks WHERE pid=@waiter AND locktype='advisory'
                            AND classid::bigint=@class AND objsubid=2 AND NOT granted)
            """,c);
        q.Parameters.AddWithValue("blocker",blocker);
        q.Parameters.AddWithValue("waiter",waiter);
        q.Parameters.AddWithValue("class",(long)lockClass);
        while(!pending.IsCompleted)
        {
            if(await q.ExecuteScalarAsync(budget.Token) is true)
                return;
            await Task.Delay(12,budget.Token);
        }
        throw new ProofFailure("Нет фактического ожидания PostgreSQL между точными PID.");
    }

    private static async Task WaitForActualExpiryAsync(NpgsqlConnection observe,DateTime expiry,CancellationToken ct)
    {
        await using var q=new NpgsqlCommand("SELECT pg_catalog.clock_timestamp()>=@expiry",observe);
        q.Parameters.AddWithValue("expiry",expiry);
        Require(await q.ExecuteScalarAsync(ct) is false,"В момент наблюдения срок ещё должен быть действующим.");
        do { await Task.Delay(12,ct); } while(await q.ExecuteScalarAsync(ct) is not true);
    }

    private static async Task<DateTime> IssueShortSessionAsync(NpgsqlConnection c,Guid session,CancellationToken ct)
    {
        await using var tx=await c.BeginTransactionAsync(ct);
        await OwnerTenantGateAsync(c,tx,A,ct);
        await using var q=new NpgsqlCommand("""
            WITH n AS MATERIALIZED (SELECT pg_catalog.clock_timestamp() AS now)
            INSERT INTO migo_session_store.verified_session(tenant_id,account_id,admission_id,session_id,starts_at,expires_at)
            SELECT @t,@subject,@admission,@session,n.now,n.now+interval '2 seconds' FROM n RETURNING expires_at
            """,c,tx);
        BindIdentity(q,A);
        q.Parameters.AddWithValue("session",session);
        if(await q.ExecuteScalarAsync(ct) is not DateTime expires)
            throw new ProofFailure("Нет срока synthetic сессии из PostgreSQL.");
        await tx.CommitAsync(ct);
        return expires;
    }

    private static async Task GrantAsync(NpgsqlConnection c,Guid tenant,Guid venue,CancellationToken ct)
    {
        await using var tx=await c.BeginTransactionAsync(ct);
        await OwnerTenantGateAsync(c,tx,tenant,ct);
        await using var q=new NpgsqlCommand("""
            INSERT INTO migo_d4_confirm.venue_permission(tenant_id,principal_id,admission_id,venue_id,permission_id)
            VALUES (@t,@subject,@admission,@venue,@id)
            """,c,tx);
        BindIdentity(q,tenant);
        q.Parameters.AddWithValue("venue",venue);
        q.Parameters.AddWithValue("id",Guid.NewGuid());
        Require(await q.ExecuteNonQueryAsync(ct)==1,"Не выдано отдельное synthetic право Confirm площадки.");
        await tx.CommitAsync(ct);
    }

    private static async Task RevokePermitAsync(NpgsqlConnection c,Guid tenant,Guid venue,CancellationToken ct)
    {
        await using var tx=await c.BeginTransactionAsync(ct);
        await OwnerTenantGateAsync(c,tx,tenant,ct);
        await using var q=new NpgsqlCommand("""
            UPDATE migo_d4_confirm.venue_permission SET revoked_at=pg_catalog.clock_timestamp()
            WHERE tenant_id=@t AND principal_id=@subject AND admission_id=@admission AND venue_id=@venue
            """,c,tx);
        BindIdentity(q,tenant);
        q.Parameters.AddWithValue("venue",venue);
        Require(await q.ExecuteNonQueryAsync(ct)==1,"Не подтверждён отдельный отзыв Confirm.");
        await tx.CommitAsync(ct);
    }

    private static async Task OwnerTenantGateAsync(NpgsqlConnection c,NpgsqlTransaction tx,Guid tenant,CancellationToken ct)
    {
        await using(var role=new NpgsqlCommand("SET LOCAL ROLE migo_owner",c,tx))
            await role.ExecuteNonQueryAsync(ct);
        Require(await PostgresVenueAuthority.BindTenantAsync(c,tx,tenant,ct),"Не привязан tenant контроллера.");
        await using var gate=new NpgsqlCommand("SELECT migo_c2_gate.lock_current_tenant()",c,tx);
        Require(await gate.ExecuteScalarAsync(ct) is true,"Issuer/revoker учётного факта обязан соблюдать tenant gate.");
    }

    private static void BindIdentity(NpgsqlCommand q,Guid tenant)
    {
        q.Parameters.AddWithValue("t",tenant);
        q.Parameters.AddWithValue("subject",Account);
        q.Parameters.AddWithValue("admission",Original);
    }

    private sealed record Counts(long Roots,long Snapshots,long Requirements,long Allocations,long Receipts,
        long Audit,long Outbox);
    private static async Task<Counts> SnapshotAsync(NpgsqlConnection c,CancellationToken ct)
    {
        await using var q=new NpgsqlCommand("""
            SELECT (SELECT count(*) FROM migo_booking.booking),(SELECT count(*) FROM migo_booking.booking_snapshot),
                   (SELECT count(*) FROM migo_booking.snapshot_requirement),(SELECT count(*) FROM migo_booking.allocation),
                   (SELECT count(*) FROM migo_d4_confirm.receipt),
                   (SELECT count(*) FROM migo_d4_effect.audit_transition),
                   (SELECT count(*) FROM migo_d4_effect.outbox_event)
            """,c);
        await using var rows=await q.ExecuteReaderAsync(ct);
        Require(await rows.ReadAsync(ct),"Нет независимого контрольного снимка.");
        return new(rows.GetInt64(0),rows.GetInt64(1),rows.GetInt64(2),rows.GetInt64(3),rows.GetInt64(4),
            rows.GetInt64(5),rows.GetInt64(6));
    }

    private static async Task CheckExactAsync(NpgsqlConnection c,Guid tenant,ConfirmBookingReceipt receipt,
        ConfirmBookingCommand command,CancellationToken ct)
    {
        await using var q=new NpgsqlCommand("""
            SELECT s.version,lower(s.game),upper(s.game),r.fingerprint, a.kind,a.resource_id,lower(a.during),upper(a.during)
            FROM migo_d4_confirm.receipt r JOIN migo_booking.booking b ON (b.tenant_id,b.id)=(r.tenant_id,r.booking_id)
            JOIN migo_booking.booking_snapshot s ON (s.tenant_id,s.booking_id,s.id,s.venue_id)=
                (r.tenant_id,r.booking_id,r.snapshot_id,r.venue_id)
            JOIN migo_booking.allocation a ON (a.tenant_id,a.booking_id,a.snapshot_id,a.venue_id)=
                (s.tenant_id,s.booking_id,s.id,s.venue_id)
            WHERE (r.tenant_id,r.principal_id,r.operation,r.command_key,r.venue_id,r.booking_id,r.snapshot_id)=
              (@tenant,@subject,'confirm_booking',@key,@venue,@booking,@snapshot)
              AND b.current_snapshot_id=@snapshot AND b.state='confirmed'
            ORDER BY a.kind DESC
            """,c);
        q.Parameters.AddWithValue("tenant",tenant);
        q.Parameters.AddWithValue("subject",Account);
        q.Parameters.AddWithValue("key",command.Key);
        q.Parameters.AddWithValue("venue",receipt.Venue);
        q.Parameters.AddWithValue("booking",receipt.Booking);
        q.Parameters.AddWithValue("snapshot",receipt.Snapshot);
        await using var r=await q.ExecuteReaderAsync(ct);
        var kinds=new List<(string Kind,ConfirmResource Resource)> {("court",command.Court)};
        if(command.Coach is {} coach)
            kinds.Add(("coach",coach));
        foreach(var (kind,resource) in kinds)
            Require(await r.ReadAsync(ct) && r.GetInt64(0)==1 && r.GetFieldValue<DateTimeOffset>(1)==command.Start &&
                    r.GetFieldValue<DateTimeOffset>(2)==command.End &&
                    r.GetFieldValue<byte[]>(3).SequenceEqual(command.Fingerprint()) && r.GetString(4)==kind &&
                    r.GetGuid(5)==resource.Id && r.GetFieldValue<DateTimeOffset>(6)==command.Start.AddSeconds(-resource.Before) &&
                    r.GetFieldValue<DateTimeOffset>(7)==command.End.AddSeconds(resource.After),
                "Не совпал точный scope/book/snapshot/fingerprint или ресурс/период durable result.");
        Require(!await r.ReadAsync(ct),"Обнаружен второй эффект у durable result.");
    }

    private static Guid Id(char family,int id)=>Guid.Parse($"{family}0000000-0000-0000-0000-{id:D12}");
    private static VerifiedVenueCalendarContext Scope(Guid tenant,Guid session) =>
        new(tenant==A?"fixture-a":"fixture-b",new(session,new(tenant,Account)));
    private static ConfirmBookingCommand At(Guid venue,Guid court,int hour,string key,bool pair) =>
        new(venue,new(court,60,120),pair?new ConfirmResource(ResourceCoach,30,0):null,
            Day.AddHours(hour),Day.AddHours(hour+1),key);
    private static void Require(bool ok,string message)
    {
        if(!ok)
            throw new ProofFailure(message);
    }
}
