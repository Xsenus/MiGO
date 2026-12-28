using MiGO.Api.Modules.Access;
using MiGO.Api.Modules.Booking;
using MiGO.Api.Modules.Schedule;
using MiGO.Stand;
using Npgsql;
using static MiGO.Schedule.ReadProbe.EffectiveAvailabilityD5Proof;

namespace MiGO.Schedule.ReadProbe;

internal static class EnrolledHoldAvailabilityProof
{
    private static readonly Guid A=Id(1,1),B=Id(1,2),A1=Id(2,1),A2=Id(2,2),Account=Id(3,6),Admission=Id(7,6),
        Court=Id(3,1),SecondCourt=Id(3,2),Coach=Id(3,3),ASession=Id(5,6),BSession=Id(5,16),
        OtherAccount=Id(3,1),OtherAdmission=Id(7,71),OtherSession=Id(5,71);
    private const int Pad=60;

    internal static async Task<int> RunAsync(string path)
    {
        var socket=StandSocket.Find(path);
        if(socket is null||!Console.IsInputRedirected) return 2;
        var passwords=new string[7];
        for(var i=0;i<passwords.Length;i++)
        {
            var value=await Console.In.ReadLineAsync();
            if(!StandSocket.IsPassword(value)) return 2;
            passwords[i]=value!;
        }
        var stage="setup";
        try
        {
            using var budget=new CancellationTokenSource(TimeSpan.FromSeconds(22));
            var ct=budget.Token;
            await using var resolver=PersistentBookingMoveProof.Source(socket,"migo_probe_resolver",passwords[0]);
            await using var sa=PersistentBookingMoveProof.Source(socket,"migo_d6b3_a",passwords[1],proveNoReset:true);
            await using var sb=PersistentBookingMoveProof.Source(socket,"migo_d6b3_b",passwords[2],proveNoReset:true);
            await using var d4=PersistentBookingMoveProof.Source(socket,"migo_d4_writer",passwords[3]);
            await using var revoke=PersistentBookingMoveProof.Source(socket,"migo_d2_revoker_a",passwords[4]);
            await using var holder=PersistentBookingMoveProof.Source(socket,"migo_d6b2_holder_a",passwords[5],proveNoReset:true);
            await using var admin=PersistentBookingMoveProof.Source(socket,"migo_bootstrap",passwords[6],maxPool:2);
            await using var observer=await admin.OpenConnectionAsync(ct);
            await using var owner=await admin.OpenConnectionAsync(ct);
            await PersistentBookingMoveProof.IdentityAsync(observer,socket.Run,"migo_bootstrap",ct);
            await PersistentBookingMoveProof.IdentityAsync(owner,socket.Run,"migo_bootstrap",ct);
            var pidA=await CleanAsync(sa,socket.Run,"migo_d6b3_a",ct);
            var pidB=await CleanAsync(sb,socket.Run,"migo_d6b3_b",ct);
            Require(new[]{pidA,pidB,observer.ProcessID,owner.ProcessID}.Distinct().Count()==4,
                "Нужны отдельные реальные backend A/B/observer/fixture owner.");
            var ea=new StandEnrolledAvailability(resolver,sa);
            var eb=new StandEnrolledAvailability(resolver,sb);
            var ordinary=new PostgresBookingConfirm(resolver,d4,ConfirmAvailabilityMode.D6CompanionOnly);
            var a=new VerifiedVenueCalendarContext("fixture-a",new(ASession,new(A,Account)));
            var b=new VerifiedVenueCalendarContext("fixture-b",new(BSession,new(B,Account)));
            var da=await DayAsync(observer,A,A1,ct);
            var da2=await DayAsync(observer,A,A2,ct);
            var db=await DayAsync(observer,B,A1,ct);
            var start=da.Start.AddHours(9);
            var end=start.AddHours(1);
            var target=new HolderTarget(A1,Id(8,1),Id(9,1));

            stage="exact pair and explicit action grant";
            // Независимые стендовые seeds; enrollment authority уже имеет свою отдельную пробу D6B2.
            var expired=target with {Booking=Id(8,2),Snapshot=Id(9,2)};
            var early=await SeedAsync(owner,A,expired,Court,start,end,ct,TimeSpan.FromMilliseconds(950));
            await WaitExpiryAsync(observer,early,ct);
            await ReleaseAsync(owner,A,expired,ct);
            await SeedAsync(owner,A,target,Court,start,end,ct);
            await SeedAsync(owner,B,target,Court,start,end,ct);
            var adjacent=new HolderTarget(A2,Id(8,3),Id(9,3));
            await SeedAsync(owner,A,adjacent,SecondCourt,end.AddSeconds(2*Pad),end.AddMinutes(12),ct);
            var legacy=new HolderTarget(A1,Id(8,4),Id(9,4));
            await SeedAsync(owner,A,legacy,Court,start.AddHours(6),end.AddHours(6),ct,enrolled:false);
            await PublishAsync(owner,da,1,Edition.Normal,ct);
            await PublishAsync(owner,da2,1,Edition.Normal,ct);
            await PublishAsync(owner,db,1,Edition.Closed,ct);
            var a2Permit=await GrantAsync(owner,da2,ct);
            var confirmedNeighbor=new ConfirmBookingCommand(A2,new(SecondCourt,0,0),new ConfirmResource(Coach,0,0),
                end.AddMinutes(20),end.AddMinutes(28),"fixture-d6b3-confirmed-neighbor");
            // This separate D6 profile intentionally has no ordinary D4 recorder. The default
            // service must reject the same valid, free pair that the D6 fixture can seed.
            var strict = new PostgresBookingConfirm(resolver, d4);
            var prior = await ImageAsync(observer,ct);
            Require(await strict.ConfirmObservedAsync(a,confirmedNeighbor,ct) is
                        {Phase:ConfirmBookingPhase.EffectsUnavailable,Result.Status:ConfirmBookingStatus.Unavailable,Result.Receipt:null}
                    && await ImageAsync(observer,ct)==prior,
                "Без обязательного журнала обычный Confirm не может записать даже свободную пару.");
            Require(await ordinary.ConfirmObservedAsync(a,confirmedNeighbor,ct) is {Phase:ConfirmBookingPhase.Committed,Result.Receipt:not null},
                "Нужно реальное соседнее confirmed назначение общего тренера.");
            var baseline=await ImageAsync(observer,ct);
            IBookingConfirmationLookup strictLookup = strict;
            Require(await strictLookup.LookupAsync(a,confirmedNeighbor,ct) is
                        {Status:ConfirmationLookupStatus.Indeterminate,Receipt:null}
                    && await strict.ConfirmObservedAsync(a,confirmedNeighbor,ct) is
                        {Phase:ConfirmBookingPhase.EffectsUnavailable,Result.Status:ConfirmBookingStatus.Indeterminate,Result.Receipt:null}
                    && await ImageAsync(observer,ct)==baseline,
                "Квитанция из отдельной пробы без аудита не должна выдаваться общей командой.");
            Require(baseline.Contains("released")&&baseline.Contains("held"),"Нужны обе сохранённые истории.");
            await GrantEnrollmentOnlyAsync(owner,ct);
            await NotQualified(ea,a,target); // Явный D6B2 Hold permit не является Confirm permission.
            await GrantAsync(owner,da,ct);
            await GrantAsync(owner,db,ct);
            Require((await ea.EvaluateAsync(a,target,ct)) is {Phase:EnrolledAvailabilityPhase.Eligible,Revision:1} &&
                    (await eb.EvaluateAsync(b,target,ct)) is {Phase:EnrolledAvailabilityPhase.PolicyDenied,
                        Decision:AvailabilityDecision.ClosedException,Revision:1},
                "Одинаковые local target IDs A/B обязаны читать именно свою публикацию и только свою пару.");
            await NotQualified(ea,b,target); // Даже действующие B route/session не превращают A LOGIN в B actor.
            await NotQualified(ea,a with {RegisteredPublicId="fixture-b"},target);
            await NotQualified(ea,a,target with {Venue=A2});
            await NotQualified(ea,a,target with {Snapshot=Id(9,99)});
            await NotQualified(ea,a,expired);
            await NotQualified(ea,a,legacy);
            Require(await ea.EvaluateAsync(a,adjacent,ct) is {Phase:EnrolledAvailabilityPhase.Eligible,Revision:1},
                "A2 рядом может проверить только свой собственный exact target.");
            await VerifyBridgeAsync(sa,a,target,start.AddSeconds(-Pad),end.AddSeconds(Pad),ct);
            var localMetadata=await RawMetadataAsync(sa,a,target,ct);
            var foreignMetadata=await RawMetadataAsync(sb,b,target,ct);
            Require(localMetadata is {Zone:"Europe/Berlin",VenueCount:1,PolicyCount:1}
                    && foreignMetadata is {Zone:"UTC",VenueCount:1,PolicyCount:1}
                    && await RawMetadataAsync(sa,b,target,ct)==new Metadata(null,0,0)
                    && await RawMetadataAsync(sa,a,target with { Snapshot=Id(9,99) },ct)==new Metadata(null,0,0),
                "Raw A/B catalog/policy должен видеть только собственную verified цель, не чужие locale/zone даже с полным binding.");
            await IssueOtherConfirmAsync(owner,ct);
            var other=a with { Session=new(OtherSession,new(A,OtherAccount)) };
            var reconcile=new ConfirmBookingCommand(A1,new(Court,Pad,Pad),new ConfirmResource(Coach,Pad,Pad),start,end,
                "fixture-d6b3-other-confirm-auth");
            Require(await ordinary.ReconcileAsync(other,reconcile,ct) is { Phase:ConfirmBookingPhase.MissingReceipt },
                "Второй аккаунт должен действительно иметь независимые актуальные D1/D2/Confirm права на A1.");
            await NotQualified(ea,other,target);
            Require(await RawMetadataAsync(sa,other,target,ct)==new Metadata(null,0,0),
                "Та же venue с current Confirm не делает другого аккаунта держателем.");
            await DirectDeniedAsync(sa,other,target,"coach",1,ct,lockResources:true);
            Require(await ImageAsync(observer,ct)==baseline,"Read-only scoped checks изменили D3/D4 state.");
            Console.WriteLine("Enrolled availability D6B3: exact whole padded pair only under current D1/D2 and explicit Confirm; A1/A2/B identical local IDs; misbound raw catalog and other authorized same-venue account see no target; released/legacy denied.");

            stage="ordinary D4, real shared coach and no enrolled transition";
            ConfirmBookingCommand same=new(A1,new(Court,Pad,Pad),new ConfirmResource(Coach,Pad,Pad),start,end,"fixture-d6b3-ordinary");
            var second=same with {Venue=A2,Court=new(SecondCourt,Pad,Pad),Key="fixture-d6b3-shared"};
            var secondAdjacent=second with {Start=end.AddSeconds(2*Pad),End=end.AddMinutes(12),Key="fixture-d6b3-adjacent"};
            foreach(var command in new[]{same,second,secondAdjacent,confirmedNeighbor with { Key="fixture-d6b3-confirmed-busy" }})
                Require(await ordinary.ConfirmObservedAsync(a,command,ct) is {Phase:ConfirmBookingPhase.AvailabilityRejected,
                    Availability:AvailabilityDecision.Occupied,Result.Receipt:null},
                    "Обычный D4 не исключает собственную пару; в A2 блокирует общий тренер и свой соседний hold.");
            try
            {
                await SeedAsync(owner,A,target with {Venue=A2,Booking=Id(8,5),Snapshot=Id(9,5)},SecondCourt,start,end,ct);
                throw new ProofFailure("GiST допустил чужую пересекающуюся пару.");
            }
            catch(PostgresException ex) when(ex.SqlState==PostgresErrorCodes.ExclusionViolation&&ex.ConstraintName=="d3_no_overlap") { }
            Require(await ImageAsync(observer,ct)==baseline,"На конфликтующем тренере остался root/alloc/receipt или изменилась история.");
            Console.WriteLine("Enrolled availability D6B3: missing D4 recorder denies default confirmation and suppresses unaudited replay/lookup; D6 companion sees original and adjacent holds, including a coach held at the other venue; actual GiST rejects overlapping shared coach and rolls back the whole contender.");

            stage="native publisher first / current D5 only";
            await using(var publishing=await owner.BeginTransactionAsync(ct))
            {
                await WriteEditionAsync(owner,publishing,da,2,Edition.Closed,ct);
                Require(await LatestAsync(observer,da,ct)==1,"Pending новая версия видна независимо до COMMIT.");
                var wait=ea.EvaluateAsync(a,target,ct);
                await WaitBlockedAsync(observer,pidA,owner.ProcessID,184161052,wait,ct);
                await publishing.CommitAsync(ct);
                Require(await wait is {Phase:EnrolledAvailabilityPhase.PolicyDenied,
                    Decision:AvailabilityDecision.ClosedException,Revision:2},"После gate выбрана не новая closed edition.");
            }
            await PublishAsync(owner,da,3,Edition.MissingCoach,ct);
            Require(await ea.EvaluateAsync(a,target,ct) is {Phase:EnrolledAvailabilityPhase.PolicyDenied,
                Decision:AvailabilityDecision.Unavailable},"Неполная актуальная пара не может выбрать старую политику.");
            await PublishAsync(owner,da,4,Edition.Stale,ct);
            Require(await ea.EvaluateAsync(a,target,ct) is {Phase:EnrolledAvailabilityPhase.PolicyDenied,
                Decision:AvailabilityDecision.Unavailable},"Latest stale не должна откатиться к старой normal.");
            await PublishAsync(owner,da,5,Edition.Normal,ct);
            Require(await ea.EvaluateAsync(a,target,ct) is {Phase:EnrolledAvailabilityPhase.Eligible,Revision:5} &&
                    await ImageAsync(observer,ct)==baseline,"Только новая открытая версия квалифицирует неизменённый hold.");
            Console.WriteLine("Enrolled availability D6B3: native tenant wait observes new closed publication; missing coach/stale latest never fall back; new open revision can qualify the identical unmodified hold.");

            stage="PG TTL after resource lock wait and no replacement";
            var shortHold=target with {Booking=Id(8,6),Snapshot=Id(9,6)};
            var shortStart=start.AddHours(4);
            var until=await SeedAsync(owner,A,shortHold,Court,shortStart,shortStart.AddMinutes(20),ct,TimeSpan.FromMilliseconds(1500));
            var withShort=await ImageAsync(observer,ct);
            await using(var blocker=await owner.BeginTransactionAsync(ct))
            {
                // Изолированный blocker берёт только resource lock, ничего не записывая, чтобы тестировать границу после tenant gate.
                await PostgresLedgerInsert.LockAsync(owner,blocker,A,[Coach],ct);
                var wait=ea.EvaluateAsync(a,shortHold,ct);
                await WaitBlockedAsync(observer,pidA,owner.ProcessID,184161053,wait,ct);
                await WaitExpiryAsync(observer,until,ct);
                await blocker.RollbackAsync(ct);
                Require(await wait is {Phase:EnrolledAvailabilityPhase.NotQualified},
                    "Сессия увидела старый hold после PG wall-clock и resource wait.");
            }
            Require(await ImageAsync(observer,ct)==withShort,"Read-only TTL check не освобождает и не меняет hold.");
            Require(await ordinary.ConfirmObservedAsync(a,same with {Start=shortStart,End=shortStart.AddMinutes(20),
                    Key="fixture-d6b3-ttl-ordinary"},ct) is {Phase:ConfirmBookingPhase.AvailabilityRejected,
                    Availability:AvailabilityDecision.Occupied,Result.Receipt:null},
                "Даже истёкший hold без release по-прежнему блокирует обычный D5.");
            Console.WriteLine("Enrolled availability D6B3: live hold becomes ineligible on actual PG clock while waiting on native resource lock; no release, ordinary D5 remains busy.");

            var free=EnrolledAttemptBoundaryProof.Demand(A1,Court,Coach,shortStart.AddHours(-1),Pad);
            stage="D6C3A control: current Confirm without Hold cannot write";
            Require(await new StandHoldEnrollment(resolver,holder).CreateAsync(other,free,ct)==EnrollmentStatus.NoAccess &&
                    await ImageAsync(observer,ct)==withShort,
                "Существующий scoped Confirm без Hold не должен создавать новую пару.");
            stage="D6C1 independent D5 Busy and fresh Hold permit on read-only lease";
            await EnrolledRecheckReadProof.RunAsync(socket.Run,resolver,d4,holder,observer,owner,other,b,
                OtherAdmission,shortHold,same with {Start=shortStart,End=shortStart.AddMinutes(20)},ct);
            stage="D6C3A existing scoped writer cannot replace the old pair";
            await EnrolledAttemptBoundaryProof.RunAsync(socket.Run,holder,observer,other,OtherAdmission,free,
                shortHold,EnrolledAttemptBoundaryProof.Demand(A1,Court,Coach,shortStart,Pad),
                adjacent,EnrolledAttemptBoundaryProof.Demand(A1,Court,Coach,end.AddSeconds(2*Pad),Pad,TimeSpan.FromSeconds(60)),ct);

            stage="durable grant and current admission loss plus clean physical lease";
            await RequireDirectOccupancyAsync(sa,a,adjacent,"coach",1,ct,expected:0,court:SecondCourt);
            await ChangeGrantAsync(owner,da2,a2Permit,ct);
            await NotQualified(ea,a,adjacent);
            await DirectDeniedAsync(sa,a,adjacent,"coach",1,ct,lockResources:true,court:SecondCourt);
            Require(await RawMetadataAsync(sa,a,adjacent,ct)==new Metadata(null,0,0),
                "У A2 после отзыва даже raw catalog/policy закрыты.");
            Require(await ea.EvaluateAsync(a,target,ct) is {Phase:EnrolledAvailabilityPhase.Eligible},
                "Отзыв D4 права A2 не касается исходного A1 holder.");
            await using(var revoker=await revoke.OpenConnectionAsync(ct))
            {
                await PersistentBookingMoveProof.IdentityAsync(revoker,socket.Run,"migo_d2_revoker_a",ct);
                await using var tx=await revoker.BeginTransactionAsync(ct);
                Require(await PostgresVenueAuthority.BindTenantAsync(revoker,tx,A,ct),"Нет scoped отзыва.");
                await using var q=new NpgsqlCommand("SELECT migo_d2_control.revoke_current('admission',@subject,@admission)",revoker,tx);
                q.Parameters.AddWithValue("subject",Account);
                q.Parameters.AddWithValue("admission",Admission);
                Require(await q.ExecuteScalarAsync(ct) is true,"Не отозвана сохранённая D1 инкарнация.");
                var wait=ea.EvaluateAsync(a,target,ct);
                await WaitBlockedAsync(observer,pidA,revoker.ProcessID,184161052,wait,ct);
                await tx.CommitAsync(ct);
                Require(await wait is {Phase:EnrolledAvailabilityPhase.NotQualified},"Отзыв D1 до первой квалификации не учтён.");
            }
            await DirectDeniedAsync(sa,a,target,"coach",5,ct,lockResources:true);
            Require(await eb.EvaluateAsync(b,target,ct) is {Phase:EnrolledAvailabilityPhase.PolicyDenied,
                        Decision:AvailabilityDecision.ClosedException} &&
                    await ImageAsync(observer,ct)==withShort &&
                    await CleanAsync(sa,socket.Run,"migo_d6b3_a",ct)==pidA &&
                    await CleanAsync(sb,socket.Run,"migo_d6b3_b",ct)==pidB,
                "Отказ не должен менять A/B или оставлять raw LOCAL на том же backend.");
            Console.WriteLine("Enrolled availability D6B3: actual Confirm grant loss and D1 revoke-first deny even direct guard; B unaffected, snapshots and receipts unchanged, LOCAL scope clears on same physical backends.");
            return 0;

            async Task NotQualified(StandEnrolledAvailability gate,VerifiedVenueCalendarContext context,HolderTarget requested)
                =>Require(await gate.EvaluateAsync(context,requested,ct) is {Phase:EnrolledAvailabilityPhase.NotQualified},
                    "Неверная или уже недействующая область не может квалифицировать hold.");
        }
        catch(Exception ex)
        {
            var info=ex is ProofFailure ? ex.Message : ex is PostgresException pg ? pg.SqlState : ex.GetType().Name;
            Console.Error.WriteLine($"Enrolled availability D6B3 runtime: {stage}: {info}");
            return 1;
        }
    }

    internal static async Task<DateTimeOffset> SeedAsync(NpgsqlConnection c,Guid tenant,HolderTarget h,Guid court,
        DateTimeOffset start,DateTimeOffset end,CancellationToken ct,TimeSpan? ttl=null,bool enrolled=true)
    {
        await using var tx=await c.BeginTransactionAsync(ct);
        await OwnerGateAsync(c,tx,tenant,ct);
        await PostgresLedgerInsert.LockAsync(c,tx,tenant,[court,Coach],ct);
        await using var clock=new NpgsqlCommand("SELECT pg_catalog.clock_timestamp()",c,tx);
        var until=new DateTimeOffset((DateTime)(await clock.ExecuteScalarAsync(ct))!)+(ttl??TimeSpan.FromMinutes(10));
        var header=new LedgerInsertHeader(tenant,h.Venue,h.Booking,h.Snapshot,start,end,true);
        if(enrolled)
            await PostgresLedgerInsert.InsertEnrolledHoldHeaderAsync(c,tx,header,until,new(Account,Admission),ct);
        else
            await PostgresLedgerInsert.InsertHoldHeaderAsync(c,tx,header,until,ct);
        await PostgresLedgerInsert.InsertAllocationAsync(c,tx,header,new(court,Guid.NewGuid(),Guid.NewGuid(),Pad,Pad),false,ct,true);
        await PostgresLedgerInsert.InsertAllocationAsync(c,tx,header,new(Coach,Guid.NewGuid(),Guid.NewGuid(),Pad,Pad),true,ct,true);
        await tx.CommitAsync(ct);
        return until;
    }

    private static async Task ReleaseAsync(NpgsqlConnection c,Guid tenant,HolderTarget h,CancellationToken ct)
    {
        await using var tx=await c.BeginTransactionAsync(ct);
        await OwnerGateAsync(c,tx,tenant,ct);
        await PostgresLedgerInsert.LockAsync(c,tx,tenant,[Court,Coach],ct);
        await using var q=new NpgsqlCommand("""
            UPDATE migo_booking.booking SET state='expired' WHERE tenant_id=@tenant AND id=@booking AND state='held';
            UPDATE migo_booking.allocation SET state='released' WHERE tenant_id=@tenant AND booking_id=@booking AND state='held';
            """,c,tx);
        q.Parameters.AddWithValue("tenant",tenant);
        q.Parameters.AddWithValue("booking",h.Booking);
        Require(await q.ExecuteNonQueryAsync(ct)==3,"Стендовый выпуск должен сохранить всю released пару.");
        await tx.CommitAsync(ct);
    }

    private static async Task GrantEnrollmentOnlyAsync(NpgsqlConnection c,CancellationToken ct)
    {
        await using var tx=await c.BeginTransactionAsync(ct);
        await OwnerGateAsync(c,tx,A,ct);
        await using var q=new NpgsqlCommand("""
            INSERT INTO migo_d6b2_fixture.permit (tenant_id,account_id,admission_id,venue_id)
            VALUES (@tenant,@subject,@admission,@venue)
            """,c,tx);
        q.Parameters.AddWithValue("tenant",A);
        q.Parameters.AddWithValue("subject",Account);
        q.Parameters.AddWithValue("admission",Admission);
        q.Parameters.AddWithValue("venue",A1);
        Require(await q.ExecuteNonQueryAsync(ct)==1,"Нужен настоящий отдельный D6B2 Hold enrollment permit.");
        await tx.CommitAsync(ct);
    }

    private static async Task IssueOtherConfirmAsync(NpgsqlConnection c,CancellationToken ct)
    {
        await using var tx=await c.BeginTransactionAsync(ct);
        await OwnerGateAsync(c,tx,A,ct);
        await using var q=new NpgsqlCommand("""
            INSERT INTO migo_session_store.membership_admission (tenant_id,account_id,admission_id)
            VALUES (@tenant,@account,@admission);
            INSERT INTO migo_session_store.verified_session (tenant_id,account_id,admission_id,session_id,starts_at,expires_at)
            VALUES (@tenant,@account,@admission,@session,clock_timestamp(),clock_timestamp()+interval '1 hour');
            INSERT INTO migo_d2_scope.venue_admission (tenant_id,account_id,admission_id,venue_id)
            VALUES (@tenant,@account,@admission,@venue);
            INSERT INTO migo_d4_confirm.venue_permission (tenant_id,principal_id,admission_id,venue_id,permission_id)
            VALUES (@tenant,@account,@admission,@venue,@permission)
            """,c,tx);
        q.Parameters.AddWithValue("tenant",A);
        q.Parameters.AddWithValue("account",OtherAccount);
        q.Parameters.AddWithValue("admission",OtherAdmission);
        q.Parameters.AddWithValue("session",OtherSession);
        q.Parameters.AddWithValue("venue",A1);
        q.Parameters.AddWithValue("permission",Guid.NewGuid());
        Require(await q.ExecuteNonQueryAsync(ct)==4,"Не созданы реальные scoped authority факты второго аккаунта.");
        await tx.CommitAsync(ct);
    }

    private static async Task ChangeGrantAsync(NpgsqlConnection c,LocalDay day,Guid permit,CancellationToken ct)
    {
        await using var tx=await c.BeginTransactionAsync(ct);
        await OwnerGateAsync(c,tx,day.Tenant,ct);
        await using var q=new NpgsqlCommand("""
            UPDATE migo_d4_confirm.venue_permission SET revoked_at=pg_catalog.clock_timestamp()
            WHERE tenant_id=@tenant AND permission_id=@permit AND revoked_at IS NULL;
            """,c,tx);
        q.Parameters.AddWithValue("tenant",day.Tenant);
        q.Parameters.AddWithValue("permit",permit);
        Require(await q.ExecuteNonQueryAsync(ct)==1,"Не отозвано точное D4 право.");
        await tx.CommitAsync(ct);
    }

    private static async Task VerifyBridgeAsync(NpgsqlDataSource source,VerifiedVenueCalendarContext context,HolderTarget target,
        DateTimeOffset lower,DateTimeOffset upper,CancellationToken ct)
    {
        await using(var c=await source.OpenConnectionAsync(ct))
        await using(var tx=await c.BeginTransactionAsync(ct))
        {
            await StandEnrolledAvailability.ConfigureAsync(c,tx,context,target,ct);
            await using var q=new NpgsqlCommand("""
                SELECT count(*), bool_and(lower(during)=@start AND upper(during)=@end
                       AND lower_inc(during) AND NOT upper_inc(during)
                       AND ((kind='court' AND resource_id=@court) OR (kind='coach' AND resource_id=@coach)))
                FROM migo_d6b3_gate.held_windows()
                """,c,tx);
            q.Parameters.AddWithValue("start",lower);
            q.Parameters.AddWithValue("end",upper);
            q.Parameters.AddWithValue("court",Court);
            q.Parameters.AddWithValue("coach",Coach);
            Require(await q.ExecuteScalarAsync(ct)is 0L,"Без tenant lock нельзя получить даже собственный exact scope.");
            Require(await StandEnrolledAvailability.LockTenantAsync(c,tx,A,ct),"Нет scoped tenant gate.");
            await using var rows=await q.ExecuteReaderAsync(ct);
            Require(await rows.ReadAsync(ct)&&rows.GetInt64(0)==2&&rows.GetBoolean(1),
                "Нужны обе canonical exact padded строки после tenant gate.");
        }
        await RequireDirectOccupancyAsync(source,context,target,"coach",1,ct,expected:0,court:Court);
        await DirectDeniedAsync(source,context,target,"coach",1,ct,lockResources:false);
        await DirectDeniedAsync(source,context,target,"coach",1,ct,lockResources:true,partial:true);
        await DirectDeniedAsync(source,context,target,"coach",2,ct,lockResources:true);
        await DirectDeniedAsync(source,context,target,"unrelated",1,ct,lockResources:true);
        await DirectDeniedAsync(source,context,target with {Venue=A2},"coach",1,ct,lockResources:true);
    }

    private sealed record Metadata(string? Zone,long VenueCount,long PolicyCount);

    private static async Task<Metadata> RawMetadataAsync(NpgsqlDataSource source,VerifiedVenueCalendarContext context,
        HolderTarget target,CancellationToken ct)
    {
        await using var c=await source.OpenConnectionAsync(ct);
        await using var tx=await c.BeginTransactionAsync(ct);
        await StandEnrolledAvailability.ConfigureAsync(c,tx,context,target,ct);
        // Даже реальный PostgreSQL advisory lock неверного tenant не должен подменять обычную DB authority.
        await using(var native=new NpgsqlCommand("SELECT pg_catalog.pg_advisory_xact_lock(184161052,pg_catalog.hashtext(@tenant))",c,tx))
        {
            native.Parameters.AddWithValue("tenant",context.Session.Scope.TenantId.ToString("D"));
            await native.ExecuteNonQueryAsync(ct);
        }
        // Нет прикладного WHERE: выбранные строки/зона ограничиваются самими RLS политиками.
        await using var q=new NpgsqlCommand("""
            SELECT (SELECT min(timezone_name) FROM migo_catalog.venue),
                   (SELECT count(tenant_id) FROM migo_catalog.venue),
                   (SELECT count(revision) FROM migo_d5_availability.publication)
            """,c,tx);
        await using var rows=await q.ExecuteReaderAsync(ct);
        Require(await rows.ReadAsync(ct),"Нет raw RLS результата.");
        return new(rows.IsDBNull(0)?null:rows.GetString(0),rows.GetInt64(1),rows.GetInt64(2));
    }

    private static async Task DirectDeniedAsync(NpgsqlDataSource source,VerifiedVenueCalendarContext context,HolderTarget target,
        string kind,long revision,CancellationToken ct,bool lockResources,bool partial=false,Guid? court=null)
    {
        try { await DirectOccupancyAsync(source,context,target,kind,revision,ct,court??Court,lockResources,partial); }
        catch(PostgresException ex) when(ex.SqlState==PostgresErrorCodes.InsufficientPrivilege) { return; }
        throw new ProofFailure("Raw bridge выдал occupancy при неподходящем lock/scope/выпуске.");
    }

    private static async Task RequireDirectOccupancyAsync(NpgsqlDataSource source,VerifiedVenueCalendarContext context,
        HolderTarget target,string kind,long revision,CancellationToken ct,long expected,Guid court)
    {
        Require(await DirectOccupancyAsync(source,context,target,kind,revision,ct,court,true,false)==expected,
            "Тот же raw actor с точными locks, живыми правами и полным scope должен получить свой bounded результат.");
    }

    private static async Task<long> DirectOccupancyAsync(NpgsqlDataSource source,VerifiedVenueCalendarContext context,
        HolderTarget target,string kind,long revision,CancellationToken ct,Guid court,bool lockResources,bool partial)
    {
        await using var c=await source.OpenConnectionAsync(ct);
        await using var tx=await c.BeginTransactionAsync(ct);
        await StandEnrolledAvailability.ConfigureAsync(c,tx,context,target,ct);
        var tenant=context.Session.Scope.TenantId;
        Require(await StandEnrolledAvailability.LockTenantAsync(c,tx,tenant,ct),"Нет fixture tenant gate в raw пробе.");
        if(lockResources) await PostgresLedgerInsert.LockAsync(c,tx,tenant,partial?[Coach]:[court,Coach],ct);
        await using var q=new NpgsqlCommand("SELECT count(*) FROM migo_d6b3_gate.read_exact_occupancy(@kind,@revision,257)",c,tx);
        q.Parameters.AddWithValue("kind",kind);
        q.Parameters.AddWithValue("revision",revision);
        return await q.ExecuteScalarAsync(ct) is long n?n:throw new ProofFailure("Нет scoped occupancy результата.");
    }

    internal static async Task<string> ImageAsync(NpgsqlConnection observer,CancellationToken ct)
    {
        await using var q=new NpgsqlCommand("""
            SELECT jsonb_build_array(
                (SELECT jsonb_agg(to_jsonb(b) ORDER BY tenant_id,id) FROM migo_booking.booking b),
                (SELECT jsonb_agg(to_jsonb(s) ORDER BY tenant_id,booking_id,id) FROM migo_booking.booking_snapshot s),
                (SELECT jsonb_agg(to_jsonb(r) ORDER BY tenant_id,booking_id,id) FROM migo_booking.snapshot_requirement r),
                (SELECT jsonb_agg(to_jsonb(a) ORDER BY tenant_id,id) FROM migo_booking.allocation a),
                (SELECT jsonb_agg(to_jsonb(k) ORDER BY tenant_id,booking_id) FROM migo_d4_confirm.receipt k))::text
            """,observer);
        return await q.ExecuteScalarAsync(ct) as string ?? throw new ProofFailure("Нет точного независимого снимка.");
    }

    private static async Task<int> CleanAsync(NpgsqlDataSource source,string run,string role,CancellationToken ct)
    {
        await using var c=await source.OpenConnectionAsync(ct);
        await PersistentBookingMoveProof.IdentityAsync(c,run,role,ct);
        await using var q=new NpgsqlCommand("""
            SELECT NOT EXISTS (SELECT FROM unnest(ARRAY['migo.tenant_id','migo.session_subject_id','migo.d6b3_venue_id',
                'migo.d6b3_booking_id','migo.d6b3_snapshot_id','migo.d6b3_session_id']) k
                WHERE nullif(current_setting(k,true),'') IS NOT NULL)
              AND NOT EXISTS(SELECT FROM migo_d6b3_gate.held_windows())
              AND NOT EXISTS(SELECT FROM migo_d5_availability.publication)
            """,c);
        Require(await q.ExecuteScalarAsync(ct)is true,"LOCAL scope не очищен или есть scoped чтение без контекста.");
        return c.ProcessID;
    }

    private static async Task WaitBlockedAsync(NpgsqlConnection c,int waiting,int blocker,int ns,Task pending,CancellationToken ct)
    {
        using var timer=CancellationTokenSource.CreateLinkedTokenSource(ct);
        timer.CancelAfter(TimeSpan.FromSeconds(2));
        await using var q=new NpgsqlCommand("""
            SELECT @blocker=ANY(pg_catalog.pg_blocking_pids(@waiting))
                AND EXISTS(SELECT FROM pg_catalog.pg_locks WHERE pid=@waiting AND NOT granted
                    AND locktype='advisory' AND classid=@ns::oid AND objsubid=2)
            """,c);
        q.Parameters.AddWithValue("waiting",waiting);
        q.Parameters.AddWithValue("blocker",blocker);
        q.Parameters.AddWithValue("ns",ns);
        while(!pending.IsCompleted)
        {
            if(await q.ExecuteScalarAsync(timer.Token)is true) return;
            await Task.Delay(10,timer.Token);
        }
        throw new ProofFailure("Не наблюдалась ожидаемая нативная блокировка PostgreSQL.");
    }

    internal static async Task WaitExpiryAsync(NpgsqlConnection observer,DateTimeOffset until,CancellationToken ct)
    {
        await using var q=new NpgsqlCommand("SELECT pg_catalog.clock_timestamp()<@until",observer);
        q.Parameters.AddWithValue("until",until);
        Require(await q.ExecuteScalarAsync(ct)is true,"Нужно наблюдать PG TTL до фактического истечения.");
        while(await q.ExecuteScalarAsync(ct)is true) await Task.Delay(10,ct);
    }

    private static Guid Id(int family,int id)=>Guid.Parse($"{family}0000000-0000-0000-0000-{id:D12}");
    private static void Require(bool condition,string message)
    {
        if(!condition) throw new ProofFailure(message);
    }
}
