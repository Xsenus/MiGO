using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using MiGO.Api.Modules.Operations;
using Xunit;

namespace MiGO.Api.Tests;

public sealed class StandAuditQualityTests
{
    private static readonly Guid A = Guid.Parse("10000000-0000-0000-0000-000000000001");
    private static readonly Guid B = Guid.Parse("10000000-0000-0000-0000-000000000002");
    private static readonly Guid Absent = Guid.Parse("10000000-0000-0000-0000-000000000003");
    private static readonly DateTimeOffset T0 = new(2027, 2, 14, 10, 0, 0, TimeSpan.Zero);
    private const StandAuditKind Move = StandAuditKind.BookingMoved;
    private const StandAuditKind Cancel = StandAuditKind.BookingCancelled;
    private const StandAuditKind Tariff = StandAuditKind.TariffVersionChanged;
    private const StandGuardOperation Booking = StandGuardOperation.BookingChange;

    [Fact]
    public void AuditUsesAnAllowlistAndAnExactMinimalPerTenantProjection()
    {
        var clock = new ProofClock();
        var journal = Journal(clock);
        Assert.Equal(StandGuardResult.Invalid, journal.Append(A, (StandAuditKind)19));
        Assert.Equal(StandGuardResult.Invalid, journal.Append(Guid.Empty, Move));
        Assert.Equal(StandGuardResult.Invalid, journal.Append(Absent, Move));
        Assert.Null(journal.Capture(Absent));
        Assert.Equal(StandGuardResult.Accepted, journal.Append(A, Move));
        clock.UtcNow = T0.AddMinutes(1).ToOffset(TimeSpan.FromHours(7));
        Assert.Equal(StandGuardResult.Accepted, journal.Append(A, Cancel));
        Assert.Equal(StandGuardResult.Accepted, journal.Append(B, Tariff));

        var snapshot = RequireArchive(journal, A);
        using var json = JsonDocument.Parse(snapshot.Contents);
        Assert.Equal(["Format", "Tenant", "Rows"], json.RootElement.EnumerateObject().Select(property => property.Name));
        foreach (var row in json.RootElement.GetProperty("Rows").EnumerateArray())
            Assert.Equal(["Sequence", "Kind", "OccurredAt"], row.EnumerateObject().Select(property => property.Name));
        Assert.Equal(A, Decode(snapshot).Tenant);
        Assert.Equal([(1, Move, T0), (2, Cancel, T0.AddMinutes(1))],
            Decode(snapshot).Rows.Select(row => (row.Sequence, row.Kind, row.OccurredAt)));
        Assert.All(Decode(snapshot).Rows, row => Assert.Equal(TimeSpan.Zero, row.OccurredAt.Offset));
        Assert.Equal(Tariff, Assert.Single(Decode(RequireArchive(journal, B)).Rows).Kind);

        clock.UtcNow = T0;
        Assert.Equal(StandGuardResult.Unavailable, journal.Append(A, Move));
        clock.UtcNow = default;
        Assert.Equal(StandGuardResult.Unavailable, journal.Append(B, Move));
        Assert.Equal(snapshot.Contents, RequireArchive(journal, A).Contents);
    }

    [Fact]
    public void RestoresFromSeparateSnapshotAndManifestFilesIntoAnEmptyTenantThenContinuesSequence()
    {
        var clock = new ProofClock();
        var source = Journal(clock);
        Assert.Equal(StandGuardResult.Accepted, source.Append(A, Move));
        clock.UtcNow = T0.AddTicks(1);
        Assert.Equal(StandGuardResult.Accepted, source.Append(A, Cancel));
        var backup = RequireArchive(source, A);
        var folder = Directory.CreateTempSubdirectory("migo-audit-proof-");
        try
        {
            var dataPath = Path.Combine(folder.FullName, "audit.json");
            var manifestPath = Path.Combine(folder.FullName, "manifest.json");
            File.WriteAllBytes(dataPath, backup.Contents);
            File.WriteAllBytes(manifestPath, JsonSerializer.SerializeToUtf8Bytes(backup.Manifest));
            var manifest = Assert.IsType<StandAuditManifest>(
                JsonSerializer.Deserialize<StandAuditManifest>(File.ReadAllBytes(manifestPath)));
            var recovered = Journal(clock);
            Assert.Empty(Decode(RequireArchive(recovered, A)).Rows);
            Assert.Equal(StandGuardResult.Accepted, recovered.Append(B, Tariff));
            var otherBefore = RequireArchive(recovered, B);
            using var file = File.OpenRead(dataPath);
            Assert.Equal(StandGuardResult.Accepted, recovered.Restore(A, manifest, file));
            Assert.Equal(backup.Manifest, RequireArchive(recovered, A).Manifest);
            Assert.Equal(backup.Contents, RequireArchive(recovered, A).Contents);
            Assert.Equal(otherBefore.Contents, RequireArchive(recovered, B).Contents);

            clock.UtcNow = T0.AddTicks(2);
            Assert.Equal(StandGuardResult.Accepted, recovered.Append(A, Tariff));
            Assert.Equal([(1, Move), (2, Cancel), (3, Tariff)],
                Decode(RequireArchive(recovered, A)).Rows.Select(row => (row.Sequence, row.Kind)));
            Assert.Equal(StandGuardResult.Unavailable, Restore(recovered, A, backup));
            Assert.Equal(3, Decode(RequireArchive(recovered, A)).Rows.Length);
        }
        finally
        {
            folder.Delete(recursive: true);
        }
    }

    [Fact]
    public void RefusesTruncationTamperingAndTrailingBytesWithoutLeavingAnyRows()
    {
        var clock = new ProofClock();
        var source = Journal(clock);
        Assert.Equal(StandGuardResult.Accepted, source.Append(A, Move));
        var original = RequireArchive(source, A);
        var otherTenant = RequireArchive(source, B);
        var target = Journal(clock);
        var changed = original.Contents.ToArray();
        changed[changed.Length / 2] ^= 1;
        foreach (var broken in new[]
        {
            original with { Contents = original.Contents[..^1] },
            original with { Contents = [.. original.Contents, (byte)' '] },
            original with { Contents = changed },
            original with { Manifest = original.Manifest with { Sha256 = new string('x', 64) } },
            original with { Manifest = original.Manifest with { Length = int.MaxValue } },
            original with { Manifest = original.Manifest with { Tenant = B } },
            otherTenant with { Manifest = otherTenant.Manifest with { Tenant = A } }
        })
        {
            Assert.Equal(StandGuardResult.Invalid, Restore(target, A, broken));
            Assert.Empty(Decode(RequireArchive(target, A)).Rows);
        }
        Assert.Equal(StandGuardResult.Accepted, Restore(target, A, original));
    }

    [Fact]
    public void ValidDigestNeverOverridesFormatDataQualityOrTheClosedSchema()
    {
        var target = Journal(new());
        const string at = "2027-02-14T10:00:00+00:00";
        var row = "{\"Sequence\":1,\"Kind\":1,\"OccurredAt\":\"" + at + "\"}";
        var oldRow = "{\"Sequence\":2,\"Kind\":1,\"OccurredAt\":\"2027-02-14T09:00:00+00:00\"}";
        var envelope = "{\"Format\":1,\"Tenant\":\"" + A + "\",\"Rows\":[";
        var valid = envelope + row + "]}";
        foreach (var invalid in new[]
        {
            valid.Replace("\"Format\":1", "\"Format\":2", StringComparison.Ordinal),
            valid.Replace("\"Format\":1", "\"Format\":2,\"Format\":1", StringComparison.Ordinal),
            valid.Replace("\"Kind\":1", "\"Kind\":36", StringComparison.Ordinal),
            valid.Replace("\"Kind\":1", "\"Kind\":1,\"Note\":\"synthetic-note-is-not-an-audit-field\"", StringComparison.Ordinal),
            valid.Replace("\"Kind\":1,", "", StringComparison.Ordinal),
            valid.Replace("\"Sequence\":1", "\"Sequence\":2", StringComparison.Ordinal),
            valid.Replace(at, "2027-02-14T17:00:00+07:00", StringComparison.Ordinal),
            envelope + "null]}",
            envelope + row + "," + row + "]}",
            envelope + row + "," + oldRow + "]}"
        })
        {
            Assert.Equal(StandGuardResult.Invalid, Restore(target, A, WithDigest(A, invalid)));
            Assert.Empty(Decode(RequireArchive(target, A)).Rows);
        }

        Assert.Equal(StandGuardResult.Accepted, Restore(target, A, WithDigest(A, valid)));
        Assert.Equal(Move, Assert.Single(Decode(RequireArchive(target, A)).Rows).Kind);
    }

    [Fact]
    public void FaultedReadIsSafelyReportedAndSuccessfulRestoreCanBeRetriedWithoutPartialState()
    {
        var holder = Journal(new());
        holder.Append(A, Move);
        var retained = RequireArchive(holder, A);
        var recovered = Journal(new());
        using var failing = new InterruptingStream(retained.Contents);
        var outcome = recovered.Restore(A, retained.Manifest, failing);
        Assert.Equal(StandGuardResult.Unavailable, outcome);
        Assert.True(failing.PartialRead);
        var failure = Assert.IsType<StandSafeFailure>(StandSafeFailure.For(outcome));
        Assert.Equal(new StandSafeFailure(503, "temporarily_unavailable", "Операция временно недоступна"), failure);
        var json = JsonSerializer.Serialize(failure);
        using var document = JsonDocument.Parse(json);
        Assert.Equal(["Status", "Code", "Title"], document.RootElement.EnumerateObject().Select(property => property.Name));
        Assert.DoesNotContain(InterruptingStream.Mark, json);
        Assert.Empty(Decode(RequireArchive(recovered, A)).Rows);
        Assert.Equal(StandGuardResult.Accepted, Restore(recovered, A, retained));
    }

    [Fact]
    public void RestoreCannotReplaceAnAppendThatOccursWhileTheFileIsBeingRead()
    {
        var source = Journal(new());
        source.Append(A, Move);
        var archive = RequireArchive(source, A);
        var target = Journal(new());
        using var file = new CallbackStream(archive.Contents, () => Assert.Equal(StandGuardResult.Accepted, target.Append(A, Tariff)));
        Assert.Equal(StandGuardResult.Unavailable, target.Restore(A, archive.Manifest, file));
        Assert.Equal(Tariff, Assert.Single(Decode(RequireArchive(target, A)).Rows).Kind);
    }

    [Fact]
    public void FailedEmptyRestoreDoesNotConsumeInstallButValidEmptyRestoreDoesOnlyOncePerTenant()
    {
        var source = Journal(new());
        var emptyA = RequireArchive(source, A);
        var emptyB = RequireArchive(source, B);
        Assert.Empty(Decode(emptyA).Rows);
        var target = Journal(new());
        Assert.Equal(StandGuardResult.Invalid, Restore(target, A, emptyA with { Contents = emptyA.Contents[..^1] }));
        Assert.Equal(StandGuardResult.Accepted, Restore(target, A, emptyA));
        Assert.Empty(Decode(RequireArchive(target, A)).Rows);
        Assert.Equal(StandGuardResult.Unavailable, Restore(target, A, emptyA));
        Assert.Equal(StandGuardResult.Accepted, Restore(target, B, emptyB));
        Assert.Equal(StandGuardResult.Accepted, target.Append(A, Move));
        Assert.Equal(1, Assert.Single(Decode(RequireArchive(target, A)).Rows).Sequence);
        Assert.Empty(Decode(RequireArchive(target, B)).Rows);
    }

    [Fact]
    public async Task TwoValidatedEmptySnapshotsCanPublishOnlyOnceToTheSameTenant()
    {
        var source = Journal(new());
        var empty = RequireArchive(source, A);
        var target = Journal(new());
        using var readyToRead = new Barrier(2);
        Task<StandGuardResult> RestoreEmptyAsync() => Task.Factory.StartNew(() =>
        {
            // Оба потока проходят предварительные проверки и начинают читать до публикации одного из них.
            using var file = new CallbackStream(empty.Contents, () => Assert.True(readyToRead.SignalAndWait(TimeSpan.FromSeconds(5))));
            return target.Restore(A, empty.Manifest, file);
        }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);

        var results = await Task.WhenAll(RestoreEmptyAsync(), RestoreEmptyAsync());
        Assert.Single(results, result => result == StandGuardResult.Accepted);
        Assert.Single(results, result => result == StandGuardResult.Unavailable);
        Assert.Empty(Decode(RequireArchive(target, A)).Rows);
        Assert.Equal(StandGuardResult.Unavailable, Restore(target, A, empty));
    }

    [Fact]
    public void BothAuditCapacityBoundsRefuseNewRowsWithoutKeepingAnUnrecoverableSnapshot()
    {
        var clock = new ProofClock();
        var byRows = new StandAuditJournal([A], clock, maxRows: 1, maxSnapshotBytes: 4096);
        Assert.Equal(StandGuardResult.Accepted, byRows.Append(A, Move));
        var first = RequireArchive(byRows, A);
        Assert.Equal(StandGuardResult.Unavailable, byRows.Append(A, Cancel));

        var byBytes = new StandAuditJournal([A], clock, maxRows: 5, maxSnapshotBytes: first.Contents.Length);
        Assert.Equal(StandGuardResult.Accepted, byBytes.Append(A, Move));
        Assert.Equal(StandGuardResult.Unavailable, byBytes.Append(A, Cancel));
        Assert.Equal(first.Contents, RequireArchive(byBytes, A).Contents);
        var another = new StandAuditJournal([A], clock, maxRows: 5, maxSnapshotBytes: first.Contents.Length);
        Assert.Equal(StandGuardResult.Accepted, Restore(another, A, first));
        Assert.Equal(first.Contents, RequireArchive(another, A).Contents);
    }

    [Fact]
    public void RequestLimitsCheckSizeAndCountBeforeChargingSeparateMonotonicWindows()
    {
        var clock = new ProofClock();
        var gate = Gate(clock);
        Assert.Equal(StandGuardResult.Invalid, gate.TryAdmit(Guid.Empty, Booking, 1, 1));
        Assert.Equal(StandGuardResult.Invalid, gate.TryAdmit(Absent, Booking, 1, 1));
        Assert.Equal(StandGuardResult.Invalid, gate.TryAdmit(A, (StandGuardOperation)5, 1, 1));
        Assert.Equal(StandGuardResult.Invalid, gate.TryAdmit(A, Booking, 0, 1));
        Assert.Equal(StandGuardResult.Invalid, gate.TryAdmit(A, Booking, 1, -1));
        Assert.Equal(StandGuardResult.TooLarge, gate.TryAdmit(A, Booking, 101, 3));
        Assert.Equal(StandGuardResult.TooLarge, gate.TryAdmit(A, Booking, 100, 4));
        Assert.Equal(StandGuardResult.Accepted, gate.TryAdmit(A, Booking, 100, 3));
        Assert.Equal(StandGuardResult.Accepted, gate.TryAdmit(A, Booking, 100, 3));
        Assert.Equal(StandGuardResult.RateLimited, gate.TryAdmit(A, Booking, 100, 3));

        clock.Timestamp = TimeSpan.FromSeconds(4).Ticks;
        Assert.Equal(StandGuardResult.Accepted, gate.TryAdmit(B, Booking, 100, 3));
        Assert.Equal(StandGuardResult.Accepted, gate.TryAdmit(A, StandGuardOperation.TariffChange, 100, 3));
        clock.Timestamp = TimeSpan.FromSeconds(5).Ticks - 1;
        Assert.Equal(StandGuardResult.RateLimited, gate.TryAdmit(A, Booking, 100, 3));
        clock.Timestamp -= 1;
        Assert.Equal(StandGuardResult.Unavailable, gate.TryAdmit(A, Booking, 100, 3));
        clock.Timestamp = TimeSpan.FromSeconds(5).Ticks;
        Assert.Equal(StandGuardResult.Accepted, gate.TryAdmit(A, Booking, 100, 3));
        Assert.Equal(StandGuardResult.Accepted, gate.TryAdmit(B, Booking, 100, 3));
        Assert.Equal(StandGuardResult.RateLimited, gate.TryAdmit(B, Booking, 100, 3));

        Assert.Equal(400, StandSafeFailure.For(StandGuardResult.Invalid)?.Status);
        Assert.Equal(413, StandSafeFailure.For(StandGuardResult.TooLarge)?.Status);
        Assert.Equal(429, StandSafeFailure.For(StandGuardResult.RateLimited)?.Status);
        Assert.Equal(503, StandSafeFailure.For(default)?.Status);
        Assert.Null(StandSafeFailure.For(StandGuardResult.Accepted));
    }

    [Fact]
    public async Task ConcurrentAcceptedAttemptsNeverExceedTheExactFixtureBudget()
    {
        var gate = Gate(new ProofClock());
        var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var tasks = Enumerable.Range(1, 16).Select(async _ =>
        {
            await start.Task;
            return gate.TryAdmit(A, Booking, 100, 3);
        }).ToArray();
        start.SetResult();
        var results = await Task.WhenAll(tasks);
        Assert.Equal(2, results.Count(result => result == StandGuardResult.Accepted));
        Assert.Equal(14, results.Count(result => result == StandGuardResult.RateLimited));
    }

    private static StandRequestLimits Gate(ProofClock clock) => new([A, B], clock, new(100, 3, 2, TimeSpan.FromSeconds(5)));
    private static StandAuditJournal Journal(ProofClock clock) => new([A, B], clock, 10, 4096);
    private static StandAuditArchive RequireArchive(StandAuditJournal journal, Guid tenant) =>
        Assert.IsType<StandAuditArchive>(journal.Capture(tenant));
    private static StandAuditSnapshot Decode(StandAuditArchive snapshot) =>
        Assert.IsType<StandAuditSnapshot>(JsonSerializer.Deserialize<StandAuditSnapshot>(snapshot.Contents));
    private static StandGuardResult Restore(StandAuditJournal journal, Guid tenant, StandAuditArchive archive)
    {
        using var data = new MemoryStream(archive.Contents, writable: false);
        return journal.Restore(tenant, archive.Manifest, data);
    }

    private static StandAuditArchive WithDigest(Guid tenant, string text)
    {
        var bytes = Encoding.UTF8.GetBytes(text);
        return new(new(tenant, bytes.Length, Convert.ToHexString(SHA256.HashData(bytes))), bytes);
    }

    private sealed class ProofClock : TimeProvider
    {
        internal DateTimeOffset UtcNow { get; set; } = T0;
        internal long Timestamp { get; set; }

        public override DateTimeOffset GetUtcNow() => UtcNow;
        public override long GetTimestamp() => Timestamp;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
    }

    private sealed class CallbackStream(byte[] bytes, Action action) : MemoryStream(bytes, writable: false)
    {
        private bool called;

        public override int Read(Span<byte> buffer)
        {
            if (!called)
            {
                called = true;
                action();
            }
            return base.Read(buffer);
        }
    }

    private sealed class InterruptingStream(byte[] bytes) : MemoryStream(bytes, writable: false)
    {
        internal const string Mark = "synthetic-unpublished-storage-detail";
        internal bool PartialRead { get; private set; }

        public override int Read(Span<byte> buffer)
        {
            if (PartialRead)
                throw new IOException(Mark);
            var count = base.Read(buffer[..Math.Min(8, buffer.Length)]);
            PartialRead = count > 0;
            return count;
        }
    }
}
