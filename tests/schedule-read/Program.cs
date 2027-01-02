using MiGO.Schedule.ReadProbe;
using MiGO.Stand;
using Npgsql;

if (args is ["--stage-lesson-fixture"])
    return LessonInterruptionProof.Write();

if (args is ["--lesson-order-local" or "--resume-lesson-local"])
{
    try { return await ServicePriceOfferProof.CheckLocalOrderAsync(args[0] == "--resume-lesson-local"); }
    catch (Exception error) when (args[0] == "--resume-lesson-local")
    {
        // Expose only categories. Never print the tab, receipt, key ring or temp path.
        return error switch
        {
            ProofFailure { Message: "Unexpected lesson handover." } => 10,
            ProofFailure { Message: "Missing temporary lesson volume." or "Missing private lesson key ring." } => 11,
            ProofFailure => 12,
            System.Text.Json.JsonException => 13,
            System.Security.Cryptography.CryptographicException => 14,
            IOException or UnauthorizedAccessException => 15,
            OperationCanceledException => 16,
            _ => 17
        };
    }
    catch (ProofFailure error)
    {
        Console.Error.WriteLine(error.Message);
        return 1;
    }
}

if (args is ["--publish-history-order"])
    return HistoryOrderProcess.Publish();

if (args is ["--check-history-orders"])
    return await HistoryOrderProcess.CheckAsync();

if (args is ["--history-orders", "watch", ..])
    return await HistoryOrderProcess.WatchAsync(args, Console.Out);

if (args is ["--history-orders", ..])
    return HistoryOrderProcess.Offline(args, Console.Out);

if (args is ["--read-tariff-history"])
    return TariffArchiveProof.Read();

if (args is ["--follow-tariff-history"])
    return TariffArchiveProof.Follow();

if (args is ["--joined-restored-profiles", var profileSocket])
    return await JoinedDurableSessionProof.RunRestoredProfilesAsync(profileSocket);

if (args is ["--channel-d2"])
    return await ChannelLinkProof.RunAsync();

if (args is ["--busy-court-migrated", var busySocket])
    return await BusyCourtProof.RunMigratedAsync(busySocket);

if (args is ["--busy-court"])
    return await BusyCourtProof.RunAsync();

if (args.Length == 2 && args[0] is "--booking-rls-write" or "--booking-rls-write-lifecycle")
    return await BookingRlsWriteProof.RunAsync(args[1], withLifecycle: args[0] == "--booking-rls-write-lifecycle");

if (args.Length == 2 && args[0] is "--booking-rls-read" or "--booking-rls-transport")
    return await BookingRlsReadProof.RunAsync(args[1], withTransport: args[0] == "--booking-rls-transport");

if (args.Length == 2 && args[0] is "--drop-http-move-ack" or "--recover-http-move-ack")
    return await MoveReceiptProof.RunHttpAckAsync(args[1], reopened: args[0] == "--recover-http-move-ack");

if (args.Length == 2 && args[0] == "--joined-move-effects")
    return await MoveReceiptProof.RunEffectsAsync(args[1]);

if (args.Length == 2 && args[0] == "--restore-joined-move")
    return await MoveReceiptProof.RunRestoreAsync(args[1]);

if (args.Length == 2 && args[0] is "--commit-move-receipt" or "--reconcile-move-receipt" or
    "--abort-move-request" or "--join-ef-move")
    return await MoveReceiptProof.RunAsync(args[1], reopened: args[0] == "--reconcile-move-receipt",
        proveAbort: args[0] == "--abort-move-request", proveEf: args[0] == "--join-ef-move");

if (args.Length == 2 && args[0] == "--persistent-booking-move")
    return await PersistentBookingMoveProof.RunAsync(args[1]);

if (args is ["--read-restored-availability", var restoredAvailabilitySocket])
    return await BookingAvailabilityReadProof.RestoredAsync(restoredAvailabilitySocket);

if (args is ["--profile-d5-fixture"])
    return await ServiceHistoryProfile.CheckFixtureAsync();

if (args is ["--profile-d5-history", var historyProfileSocket])
    return await ServiceHistoryProfile.RunAsync(historyProfileSocket);

if (args is ["--confirm-effective-availability", var availabilitySocket])
    return await EffectiveAvailabilityD5Proof.RunAsync(availabilitySocket);

if (args is ["--enrolled-hold-effects", var effectsSocket])
    return await EnrolledHoldExecutionProof.RunAsync(effectsSocket, effects:true);

if (args is ["--restore-enrolled-hold-effects", var restoreEffectsSocket])
    return await EnrolledHoldExecutionProof.RunRestoreAsync(restoreEffectsSocket);

if (args is ["--enrolled-hold-without-recorder", var noRecorderSocket])
    return await EnrolledHoldEffectsProof.RunMissingRecorderAsync(noRecorderSocket);

if (args is ["--execute-enrolled-hold", var executeEnrolledSocket])
    return await EnrolledHoldExecutionProof.RunAsync(executeEnrolledSocket);

if (args is ["--prepare-enrolled-hold", var prepareEnrolledSocket])
    return await EnrolledHoldPrepareProof.RunAsync(prepareEnrolledSocket);

if (args is ["--observe-expired-enrolled-pair", var joinedObservationSocket])
    return await JoinedEnrolledRecheckProof.RunAsync(joinedObservationSocket);

if (args is ["--prove-scoped-capacity-availability", var scopedCapacitySocket])
    return await PendingHoldWitnessProof.RunScopedCapacityAsync(scopedCapacitySocket);

if (args is ["--prove-shared-coach-availability", var sharedCoachAvailabilitySocket])
    return await PendingHoldWitnessProof.RunSharedCoachAvailabilityAsync(sharedCoachAvailabilitySocket);

if (args is ["--prove-managed-late-edition-rollback", var managedLateEditionSocket])
    return await PendingHoldWitnessProof.RunManagedLateEditionAsync(managedLateEditionSocket);

if (args is ["--prove-managed-full-graph-rollback", var managedFullGraphSocket])
    return await PendingHoldWitnessProof.RunManagedFullGraphAsync(managedFullGraphSocket);

if (args is ["--prove-managed-prewrite-row", var managedPrewriteRowSocket])
    return await PendingHoldWitnessProof.RunManagedPrewriteRowAsync(managedPrewriteRowSocket);

if (args is ["--prove-managed-prewrite-resource", var managedPrewriteResourceSocket])
    return await PendingHoldWitnessProof.RunManagedPrewriteResourceAsync(managedPrewriteResourceSocket);

if (args is ["--prove-managed-prewrite-tenant", var managedPrewriteTenantSocket])
    return await PendingHoldWitnessProof.RunManagedPrewriteTenantAsync(managedPrewriteTenantSocket);

if (args is ["--prove-managed-prewrite-admission", var managedPrewriteAdmissionSocket])
    return await PendingHoldWitnessProof.RunManagedPrewriteAdmissionAsync(managedPrewriteAdmissionSocket);

if (args is ["--prove-pending-release-availability", var releaseAvailabilitySocket])
    return await PendingHoldWitnessProof.RunReleaseAvailabilityAsync(releaseAvailabilitySocket);

if (args is ["--prove-pending-hold-policy", var pendingPolicySocket])
    return await PendingHoldWitnessProof.RunPolicyAsync(pendingPolicySocket);

if (args is ["--prove-pending-hold-authority", var pendingAuthoritySocket])
    return await PendingHoldWitnessProof.RunAuthorityAsync(pendingAuthoritySocket);

if (args.Length == 2 && args[0] is "--seed-pending-hold-witness" or "--prove-pending-hold-witness")
    return await PendingHoldWitnessProof.RunAsync(args[1], seed: args[0] == "--seed-pending-hold-witness");

if (args is ["--reconcile-historical-hold", var historicalHoldSocket])
    return await HistoricalHoldReceiptProof.RunAsync(historicalHoldSocket);

if (args is ["--abort-provisional-expiry", var abortExpirySocket])
    return await ProvisionalExpiryAbortProof.RunAsync(abortExpirySocket);

if (args is ["--enrolled-hold-availability", var enrolledAvailabilitySocket])
    return await EnrolledHoldAvailabilityProof.RunAsync(enrolledAvailabilitySocket);

if (args is ["--enrolled-hold-holder", var holderSocket])
    return await EnrolledHoldHolderProof.RunAsync(holderSocket);

if (args is ["--confirm-durable-booking", var confirmSocket])
    return await DurableBookingConfirmProof.RunAsync(confirmSocket);

if (args is ["--lookup-durable-booking", var lookupSocket])
    return await DurableBookingConfirmProof.LookupAfterExitAsync(lookupSocket);

if (args.Length == 2 && args[0] is "--joined-durable-session" or "--joined-restored-session" or "--joined-profile-session")
    return await JoinedDurableSessionProof.RunAsync(args[1],
        restored: args[0] == "--joined-restored-session", profiles: args[0] == "--joined-profile-session");

if (args.Length == 2 && args[0] is "--session-store-live" or "--session-store-restored")
    return await DurableSessionStoreProof.RunAsync(args[1], restored: args[0] == "--session-store-restored");

if (args.Length == 2 && args[0] is "--persistent-booking-read" or "--persistent-booking-reopened")
    return await PersistentAuthorityProof.RunAsync(args[1], reopened: args[0] == "--persistent-booking-reopened");

var socket = args.Length == 1 ? StandSocket.Find(args[0]) : null;
if (socket is null || !Console.IsInputRedirected)
{
    Console.Error.WriteLine("Schedule read: нужен приватный сокет одноразового стенда и пароль через stdin.");
    return 2;
}

var password = await Console.In.ReadLineAsync();
if (!StandSocket.IsPassword(password))
{
    Console.Error.WriteLine("Schedule read: одноразовый пароль не получен.");
    return 2;
}

// Только тестовый bootstrap на собственном Unix-сокете. В application host и его окружение пароль не передаётся.
var settings = new NpgsqlConnectionStringBuilder
{
    Host = socket.Path,
    Database = StandSocket.Database,
    Port = StandSocket.Port,
    Username = "migo_bootstrap",
    Password = password,
    SslMode = SslMode.Disable,
    Pooling = false,
    Enlist = false,
    Timeout = 2,
    CommandTimeout = 3,
    IncludeErrorDetail = false,
};

try
{
    await using var source = NpgsqlDataSource.Create(settings.ConnectionString);
    using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(16));
    await using var writer = await source.OpenConnectionAsync(deadline.Token);
    await using var reader = await source.OpenConnectionAsync(deadline.Token);
    await new ScheduleReadProof(writer, reader).RunAsync(socket.Run, deadline.Token);
    return 0;
}
catch (PostgresException error)
{
    Console.Error.WriteLine($"Schedule read: неожиданный SQLSTATE {error.SqlState}.");
    return 1;
}
catch (Exception error) when (error is NpgsqlException or InvalidOperationException or
                              TimeoutException or OperationCanceledException)
{
    Console.Error.WriteLine(error is ProofFailure failure ? failure.Message : $"Schedule read: {error.GetType().Name}.");
    return 1;
}
