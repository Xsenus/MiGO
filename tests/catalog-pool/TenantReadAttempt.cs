using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Npgsql;

namespace MiGO.Catalog.PoolProbe;

internal sealed class ProofFailure(string message) : InvalidOperationException(message);

internal sealed class ScopeNotBound() : InvalidOperationException("Tenant не установлен для текущей попытки.");

internal sealed class CatalogReadContext(DbContextOptions<CatalogReadContext> options) : DbContext(options);

internal sealed class ScopeSnapshot
{
    public int Backend { get; init; }
    public string TransactionId { get; init; } = "";
    public Guid? Scope { get; init; }
    public Guid[] Tenants { get; init; } = [];
    public Guid[] Venues { get; init; } = [];
    public string[] Zones { get; init; } = [];
}

// Учебный владелец read-only попытки. Не зарегистрирован в приложении, не определяет права человека.
internal sealed class TenantReadAttempt(NpgsqlConnection connection, NpgsqlTransaction transaction, Guid trustedTenant)
    : IAsyncDisposable
{
    private bool _bound;
    private bool _broken;
    private bool _finished;
    private readonly CatalogReadContext _db = new(new DbContextOptionsBuilder<CatalogReadContext>()
        .UseNpgsql(connection).Options);

    private const string SnapshotSql = """
        SELECT pg_backend_pid() AS "Backend", pg_current_xact_id()::text AS "TransactionId",
               migo_catalog.tenant_scope() AS "Scope",
               ARRAY(SELECT id FROM migo_catalog.tenant ORDER BY id) AS "Tenants",
               ARRAY(SELECT id FROM migo_catalog.venue ORDER BY id) AS "Venues",
               ARRAY(SELECT timezone_name FROM migo_catalog.venue ORDER BY id) AS "Zones"
        """;

    internal static async Task<TenantReadAttempt> BeginAsync(
        NpgsqlConnection connection, Guid trustedTenant, CancellationToken token)
    {
        var transaction = await connection.BeginTransactionAsync(token);
        var attempt = new TenantReadAttempt(connection, transaction, trustedTenant);
        try
        {
            await using var readOnly = new NpgsqlCommand("SET TRANSACTION READ ONLY", connection, transaction);
            await readOnly.ExecuteNonQueryAsync(token);
            await attempt._db.Database.UseTransactionAsync(transaction, token);
            return attempt;
        }
        catch
        {
            await attempt.DisposeAsync();
            throw;
        }
    }

    internal async Task BindAsync(CancellationToken token)
    {
        RequireActive();
        _bound = false;
        try
        {
            token.ThrowIfCancellationRequested();
            var expected = trustedTenant.ToString("D");
            await using var bind = new NpgsqlCommand("SELECT set_config('migo.tenant_id', @tenant, true)", connection, transaction);
            bind.Parameters.AddWithValue("tenant", expected);
            if (await bind.ExecuteScalarAsync(token) is not string bound || bound != expected)
            {
                throw new ProofFailure("Не установлена область текущей транзакции.");
            }

            _bound = true;
        }
        catch
        {
            _broken = true;
            throw;
        }
    }

    internal async Task<ScopeSnapshot> ReadEfAndRawAsync(CancellationToken token)
    {
        if (!_bound)
        {
            throw new ScopeNotBound();
        }

        try
        {
            if (!ReferenceEquals(_db.Database.GetDbConnection(), connection) ||
                !ReferenceEquals(_db.Database.CurrentTransaction?.GetDbTransaction(), transaction))
            {
                throw new ProofFailure("EF не привязан к тому же NpgsqlConnection и DbTransaction.");
            }

            var ef = await _db.Database.SqlQueryRaw<ScopeSnapshot>(SnapshotSql).SingleAsync(token);
            await using var command = new NpgsqlCommand(SnapshotSql, connection, transaction);
            await using var reader = await command.ExecuteReaderAsync(token);
            if (!await reader.ReadAsync(token))
            {
                throw new ProofFailure("Пустой диагностический снимок.");
            }

            var raw = new ScopeSnapshot
            {
                Backend = reader.GetInt32(0),
                TransactionId = reader.GetString(1),
                Scope = reader.IsDBNull(2) ? null : reader.GetGuid(2),
                Tenants = reader.GetFieldValue<Guid[]>(3),
                Venues = reader.GetFieldValue<Guid[]>(4),
                Zones = reader.GetFieldValue<string[]>(5),
            };
            if (await reader.ReadAsync(token) || raw.Backend != connection.ProcessID || ef.Backend != raw.Backend ||
                string.IsNullOrWhiteSpace(raw.TransactionId) || ef.TransactionId != raw.TransactionId ||
                raw.Scope != trustedTenant || ef.Scope != trustedTenant || !ef.Tenants.SequenceEqual(raw.Tenants) ||
                !ef.Venues.SequenceEqual(raw.Venues) || !ef.Zones.SequenceEqual(raw.Zones))
            {
                throw new ProofFailure("Разошлись физический backend, транзакция, tenant либо точные строки EF/raw.");
            }

            return raw;
        }
        catch
        {
            _bound = false;
            _broken = true;
            throw;
        }
    }

    // Проверочный GUC без клубного запроса нужен только для наблюдения результата ROLLBACK TO.
    internal async Task<Guid?> ObserveScopeAsync(CancellationToken token)
    {
        await using var command = new NpgsqlCommand("SELECT migo_catalog.tenant_scope()", connection, transaction);
        return await command.ExecuteScalarAsync(token) is Guid scope ? scope : null;
    }

    internal async Task SaveAsync(string name, CancellationToken token)
    {
        RequireActive();
        try
        {
            await transaction.SaveAsync(name, token);
        }
        catch
        {
            _bound = false;
            _broken = true;
            throw;
        }
    }

    internal async Task RollbackToAsync(string name, CancellationToken token)
    {
        RequireActive();
        _bound = false; // До повторной явной установки области чтение закрыто даже при сохранившемся GUC.
        try
        {
            await transaction.RollbackAsync(name, token);
        }
        catch
        {
            _broken = true;
            throw;
        }
    }

    internal async Task FaultAsync(string syntheticSql, CancellationToken token)
    {
        if (!_bound)
        {
            throw new ScopeNotBound();
        }

        try
        {
            await using var command = new NpgsqlCommand(syntheticSql, connection, transaction);
            await command.ExecuteNonQueryAsync(token);
        }
        catch
        {
            _bound = false;
            _broken = true;
            throw;
        }
    }

    internal Task EndAsync(bool commit, CancellationToken token)
    {
        if (_finished || (commit && (!_bound || _broken)))
        {
            throw new ScopeNotBound();
        }

        _finished = true;
        _bound = false;
        return commit ? transaction.CommitAsync(token) : transaction.RollbackAsync(token);
    }

    private void RequireActive()
    {
        if (_finished || _broken)
        {
            throw new ScopeNotBound();
        }
    }

    public async ValueTask DisposeAsync()
    {
        _finished = true;
        _bound = false;
        try
        {
            await _db.DisposeAsync();
        }
        finally
        {
            await transaction.DisposeAsync();
        }
    }
}
