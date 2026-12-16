using System.Data;
using System.Data.Common;
using MiGO.Api.Modules.Access;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Storage;
using Npgsql;

namespace MiGO.Schedule.ReadProbe;

// Здесь находится единственная реализация DML внутренней команды, без продуктового DbContext/DI.
internal sealed class StandEfBookingCas(bool collectEvidence = false) : IScopedVenueBookingCas
{
    internal sealed record Evidence(Guid Context, VenueBookingPendingAttempt Server, int Affected);
    internal Evidence? LastEvidence { get; private set; }
    private int started;
    internal int Started => Volatile.Read(ref started);

    public async ValueTask<int> SetItemAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        ScopedVenueBookingChange change, CancellationToken ct)
    {
        LastEvidence = null;
        Ensure(connection.State == ConnectionState.Open && ReferenceEquals(transaction.Connection, connection));
        await using var db = new WriteContext(new DbContextOptionsBuilder<WriteContext>()
            .UseNpgsql(connection, contextOwnsConnection: false,
                npgsqlOptionsAction: options => options.CommandTimeout(connection.CommandTimeout))
            .UseQueryTrackingBehavior(QueryTrackingBehavior.NoTracking).AddInterceptors(UpdateGuard.Instance).Options,
            this, connection, transaction);
        await db.Database.UseTransactionAsync(transaction, ct);
        Ensure(ReferenceEquals(db.Database.GetDbConnection(), connection) &&
               ReferenceEquals(db.Database.CurrentTransaction?.GetDbTransaction(), transaction) &&
               !db.Database.CreateExecutionStrategy().RetriesOnFailure && !db.ChangeTracker.Entries().Any());
        VenueBookingPendingAttempt? before = collectEvidence ? await ObserveAsync(db, change, ct) : null;

        // Площадка не является частью RLS уровня клуба: фильтр должен быть в самом CAS.
        var affected = await db.Set<BookingLink>().TagWith("migo-c2-move")
            .Where(b => b.Tenant == change.Tenant && b.Venue == change.Venue && b.Booking == change.Booking &&
                        b.Revision == change.ExpectedRevision)
            .ExecuteUpdateAsync(b => b.SetProperty(x => x.Item, change.Item), ct);

        Ensure(db.Started == 1 && !db.ChangeTracker.Entries().Any());
        if (before is { } observed)
        {
            Ensure(observed == await ObserveAsync(db, change, ct));
            LastEvidence = new(db.ContextId.InstanceId, observed, affected);
        }
        return affected;
    }

    private static async Task<VenueBookingPendingAttempt> ObserveAsync(WriteContext db, ScopedVenueBookingChange scope,
        CancellationToken ct)
    {
        // EF также читает настоящее серверное состояние. Ни параметры, ни PID/XID не логируются.
        var states = await db.Database.SqlQuery<ServerState>($"""
            SELECT pg_backend_pid() AS "BackendPid", pg_current_xact_id()::text AS "Xid"
            WHERE current_setting('migo.tenant_id',true)={scope.Tenant.ToString("D")}
              AND current_setting('migo.c3_venue_id',true)={scope.Venue.ToString("D")}
            """).ToListAsync(ct);
        Ensure(states.Count == 1 && states[0].BackendPid == db.Lease.ProcessID);
        return new(states[0].BackendPid, states[0].Xid);
    }

    private sealed class UpdateGuard : DbCommandInterceptor
    {
        internal static readonly UpdateGuard Instance = new();

        public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(DbCommand command,
            CommandEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            if (eventData.Context is not WriteContext db ||
                eventData.CommandSource != CommandSource.ExecuteUpdate ||
                !ReferenceEquals(command.Connection, db.Lease) || !ReferenceEquals(command.Transaction, db.Transaction))
                throw new ProofFailure("EF DML не использует точный заимствованный lease/transaction.");
            Ensure(++db.Started == 1);
            Interlocked.Increment(ref db.Cas.started);
            return ValueTask.FromResult(result);
        }
    }

    private sealed class WriteContext(DbContextOptions<WriteContext> options, StandEfBookingCas cas,
        NpgsqlConnection connection, NpgsqlTransaction transaction) : DbContext(options)
    {
        internal StandEfBookingCas Cas { get; } = cas;
        internal NpgsqlConnection Lease { get; } = connection;
        internal NpgsqlTransaction Transaction { get; } = transaction;
        internal int Started { get; set; }

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            var entity = modelBuilder.Entity<BookingLink>();
            entity.ToTable("booking", "migo_c1_read");
            entity.HasKey(b => new { b.Tenant, b.Venue, b.Booking });
            entity.Property(b => b.Tenant).HasColumnName("tenant_id");
            entity.Property(b => b.Venue).HasColumnName("venue_id");
            entity.Property(b => b.Booking).HasColumnName("id");
            entity.Property(b => b.Item).HasColumnName("item_id");
            entity.Property(b => b.Revision).HasColumnName("revision");
        }
    }

    private sealed class BookingLink
    {
        public Guid Tenant { get; set; }
        public Guid Venue { get; set; }
        public Guid Booking { get; set; }
        public Guid Item { get; set; }
        public long Revision { get; set; }
    }

    private sealed class ServerState
    {
        public int BackendPid { get; set; }
        public string Xid { get; set; } = "";
    }

    private static void Ensure(bool condition)
    {
        if (!condition)
            throw new ProofFailure("EF не подтвердил один scoped DML без retry/ChangeTracker на неизменном backend.");
    }
}
