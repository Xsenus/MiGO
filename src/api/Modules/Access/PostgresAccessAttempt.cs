using System.Data;
using Npgsql;

namespace MiGO.Api.Modules.Access;

// ROLLBACK TO может стереть оба SET LOCAL. Проверенный scope живёт ровно одну попытку,
// независимо от savepoint и повторного использования соединения пулом.
internal sealed class PostgresAccessAttempt : IAsyncDisposable
{
    private readonly NpgsqlConnection connection;
    private readonly StandAccountScope scope;
    private readonly VenueSessionAuthority authority;
    private NpgsqlTransaction? transaction;

    private PostgresAccessAttempt(NpgsqlConnection connection, NpgsqlTransaction transaction,
        StandAccountScope scope, VenueSessionAuthority authority)
    {
        this.connection = connection;
        this.transaction = transaction;
        this.scope = scope;
        this.authority = authority;
    }

    internal NpgsqlTransaction Transaction => transaction ?? throw new ObjectDisposedException(nameof(PostgresAccessAttempt));

    internal static async ValueTask<PostgresAccessAttempt> BeginAsync(NpgsqlConnection connection,
        StandAccountScope scope, VenueSessionAuthority authority, CancellationToken ct) =>
        new(connection, await connection.BeginTransactionAsync(IsolationLevel.ReadCommitted, ct), scope, authority);

    internal Task<bool> BindAsync(StandAccountScope requested, CancellationToken ct) =>
        requested == scope
            ? PostgresVenueAuthority.BindAccessScopeAsync(connection, Transaction, scope, authority, ct)
            : Task.FromResult(false);

    public async ValueTask DisposeAsync()
    {
        if (transaction is { } tx)
        {
            transaction = null;
            await tx.DisposeAsync();
        }
    }
}
