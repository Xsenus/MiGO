using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace MiGO.Api.Modules.Operations;

internal enum StandAuditKind { Unknown, BookingMoved, BookingCancelled, TariffVersionChanged }

internal sealed record StandAuditRow(int Sequence, StandAuditKind Kind, DateTimeOffset OccurredAt);
internal sealed record StandAuditSnapshot(int Format, Guid Tenant, StandAuditRow[] Rows);
internal sealed record StandAuditManifest(Guid Tenant, int Length, string Sha256);
internal sealed record StandAuditArchive(StandAuditManifest Manifest, byte[] Contents);

// Синтетический журнал. Схема хранит только разрешённый вид, порядковый номер, UTC и область.
// Ни команды, ни бизнес-ID, ни субъект, ни произвольный текст не входят в форму записи/восстановления.
internal sealed class StandAuditJournal
{
    private const int Format = 1;
    private static readonly JsonSerializerOptions SnapshotJson = new()
    {
        AllowDuplicateProperties = false,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        RespectRequiredConstructorParameters = true,
        MaxDepth = 4
    };

    private readonly object gate = new();
    private readonly TimeProvider clock;
    private readonly int maxRows;
    private readonly int maxSnapshotBytes;
    private readonly Dictionary<Guid, JournalState> journal;

    private sealed record JournalState(List<StandAuditRow> Rows, int CanonicalBytes, bool SnapshotInstalled = false);

    internal StandAuditJournal(IEnumerable<Guid> tenants, TimeProvider clock, int maxRows, int maxSnapshotBytes)
    {
        // Верхние технические границы самого учебного формата, не политика хранения.
        if (maxRows is < 1 or > 4096)
            throw new ArgumentOutOfRangeException(nameof(maxRows));
        var emptyLength = Serialize(new StandAuditSnapshot(Format, Guid.Empty, [])).Length;
        if (maxSnapshotBytes < emptyLength || maxSnapshotBytes > 1_048_576)
            throw new ArgumentOutOfRangeException(nameof(maxSnapshotBytes));
        this.clock = clock;
        this.maxRows = maxRows;
        this.maxSnapshotBytes = maxSnapshotBytes;
        journal = tenants.Where(tenant => tenant != Guid.Empty).Distinct()
            .ToDictionary(tenant => tenant, _ => new JournalState([], emptyLength));
    }

    internal StandGuardResult Append(Guid tenant, StandAuditKind kind)
    {
        lock (gate)
        {
            return AppendLocked(tenant, kind, clock.GetUtcNow(), null);
        }
    }

    // The local editor already holds the session and policy locks. Do not wait after
    // sampling the session time. The only commit here is a nonblocking plan swap.
    internal bool TryRecordTariffChange(Guid tenant, DateTimeOffset sessionTime, Func<bool> tryPublish)
    {
        if (!Monitor.TryEnter(gate)) return false;
        try
        {
            return AppendLocked(tenant, StandAuditKind.TariffVersionChanged, sessionTime, tryPublish)
                == StandGuardResult.Accepted;
        }
        finally { Monitor.Exit(gate); }
    }

    private StandGuardResult AppendLocked(Guid tenant, StandAuditKind kind, DateTimeOffset instant, Func<bool>? tryPublish)
    {
        if (!journal.TryGetValue(tenant, out var state) || !IsKnown(kind))
            return StandGuardResult.Invalid;
        var rows = state.Rows;
        var now = instant.ToUniversalTime();
        if (now == default || (rows.Count != 0 && now < rows[^1].OccurredAt) || rows.Count == maxRows)
            return StandGuardResult.Unavailable;

        var row = new StandAuditRow(rows.Count + 1, kind, now);
        // Reserve the entire row before publishing. Capture and Restore share this lock.
        var nextBytes = state.CanonicalBytes + JsonSerializer.SerializeToUtf8Bytes(row, SnapshotJson).Length +
            (rows.Count == 0 ? 0 : 1);
        if (nextBytes > maxSnapshotBytes)
            return StandGuardResult.Unavailable;

        var next = state with { CanonicalBytes = nextBytes };
        rows.EnsureCapacity(rows.Count + 1);
        if (tryPublish is not null && !tryPublish())
            return StandGuardResult.Unavailable;
        rows.Add(row);
        journal[tenant] = next;
        return StandGuardResult.Accepted;
    }

    internal StandAuditArchive? Capture(Guid tenant)
    {
        lock (gate)
        {
            if (!journal.TryGetValue(tenant, out var state))
                return null;
            var contents = Serialize(new StandAuditSnapshot(Format, tenant, [.. state.Rows]));
            if (contents.Length > maxSnapshotBytes)
                return null;
            var manifest = new StandAuditManifest(tenant, contents.Length, Convert.ToHexString(SHA256.HashData(contents)));
            return new(manifest, contents);
        }
    }

    // Ожидаемый манифест получен доверенным отдельно от потока снимка. SHA-256 сверяет байты, не удостоверяет автора.
    internal StandGuardResult Restore(Guid tenant, StandAuditManifest? manifest, Stream? source)
    {
        if (tenant == Guid.Empty || manifest is null || manifest.Tenant != tenant || source is null ||
            manifest.Length is <= 0 || manifest.Length > maxSnapshotBytes ||
            manifest.Sha256 is not { Length: 64 } || !TryDigest(manifest.Sha256, out var expected))
            return StandGuardResult.Invalid;

        lock (gate)
        {
            if (!journal.ContainsKey(tenant))
                return StandGuardResult.Invalid;
        }

        StandAuditSnapshot? restored;
        try
        {
            var bytes = new byte[manifest.Length];
            source.ReadExactly(bytes);
            if (source.ReadByte() != -1 || !CryptographicOperations.FixedTimeEquals(SHA256.HashData(bytes), expected))
                return StandGuardResult.Invalid;
            restored = JsonSerializer.Deserialize<StandAuditSnapshot>(bytes, SnapshotJson);
        }
        catch (EndOfStreamException)
        {
            return StandGuardResult.Invalid;
        }
        catch (JsonException)
        {
            return StandGuardResult.Invalid;
        }
        catch (Exception error) when (error is IOException or ObjectDisposedException or NotSupportedException)
        {
            return StandGuardResult.Unavailable;
        }

        if (restored is null || restored.Format != Format || restored.Tenant != tenant ||
            restored.Rows is null || restored.Rows.Length > maxRows)
            return StandGuardResult.Invalid;
        var previous = DateTimeOffset.MinValue;
        for (var index = 0; index < restored.Rows.Length; index++)
        {
            var row = restored.Rows[index];
            if (row is null || row.Sequence != index + 1 || !IsKnown(row.Kind) || row.OccurredAt == default ||
                row.OccurredAt.Offset != TimeSpan.Zero || row.OccurredAt < previous)
                return StandGuardResult.Invalid;
            previous = row.OccurredAt;
        }

        var canonicalBytes = Serialize(restored).Length;
        if (canonicalBytes > maxSnapshotBytes)
            return StandGuardResult.Invalid;

        // Установка только в новый пустой журнал и ровно один раз, даже для снимка без записей.
        // Чтение файла не держит lock и не перезаписывает запись, появившуюся параллельно.
        lock (gate)
        {
            var current = journal[tenant];
            if (current.SnapshotInstalled || current.Rows.Count != 0)
                return StandGuardResult.Unavailable;
            journal[tenant] = new([.. restored.Rows], canonicalBytes, SnapshotInstalled: true);
            return StandGuardResult.Accepted;
        }
    }

    private static byte[] Serialize(StandAuditSnapshot snapshot) => JsonSerializer.SerializeToUtf8Bytes(snapshot, SnapshotJson);

    private static bool IsKnown(StandAuditKind kind) => kind is
        StandAuditKind.BookingMoved or StandAuditKind.BookingCancelled or StandAuditKind.TariffVersionChanged;

    private static bool TryDigest(string hex, out byte[] digest)
    {
        try
        {
            digest = Convert.FromHexString(hex);
            return true;
        }
        catch (FormatException)
        {
            digest = [];
            return false;
        }
    }
}
