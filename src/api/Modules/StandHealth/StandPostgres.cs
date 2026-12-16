using Npgsql;
using MiGO.Stand;

namespace MiGO.Api.Modules.StandHealth;

internal sealed class StandPostgres : IAsyncDisposable
{
    private const string Probe = """
        SELECT current_database() = 'migo_stand'
           AND current_user = 'migo_api'
           AND current_setting('migo.stand_run', true) = @run
           AND NOT has_database_privilege(current_user, current_database(), 'CREATE')
           AND NOT has_database_privilege(current_user, current_database(), 'TEMPORARY')
           AND NOT has_schema_privilege(current_user, 'public', 'CREATE')
           AND NOT pg_has_role(current_user, 'migo_owner', 'SET')
           AND EXISTS (
               SELECT 1 FROM pg_roles WHERE rolname = current_user
                 AND NOT rolsuper AND NOT rolcreatedb AND NOT rolcreaterole
                 AND NOT rolreplication AND NOT rolbypassrls AND NOT rolinherit
           )
        """;

    private readonly NpgsqlDataSource? _source;
    private readonly string? _run;

    internal StandPostgres(IConfiguration configuration)
    {
        var socket = StandSocket.Find(configuration["MiGO:Stand:SocketDirectory"]);
        var password = configuration["MiGO:Stand:DatabasePassword"];

        // Только одноразовый Unix-сокет и фиксированная роль. Здесь нет клиентского DSN или TCP.
        if (socket is null || !StandSocket.IsPassword(password))
        {
            return;
        }

        var connection = new NpgsqlConnectionStringBuilder
        {
            Host = socket.Path,
            Port = StandSocket.Port,
            Database = StandSocket.Database,
            Username = "migo_api",
            Password = password,
            SslMode = SslMode.Disable,
            Timeout = 1,
            CommandTimeout = 1,
            MaxPoolSize = 4,
            IncludeErrorDetail = false,
        };
        _source = NpgsqlDataSource.Create(connection.ConnectionString);
        _run = socket.Run;
    }

    internal async Task<bool> IsReady(CancellationToken request)
    {
        if (_source is null || _run is null)
        {
            return false;
        }

        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(request);
        deadline.CancelAfter(TimeSpan.FromSeconds(2));
        try
        {
            await using var connection = await _source.OpenConnectionAsync(deadline.Token);
            await using var probe = new NpgsqlCommand(Probe, connection);
            probe.Parameters.AddWithValue("run", _run);
            return await probe.ExecuteScalarAsync(deadline.Token) is true;
        }
        catch (NpgsqlException)
        {
            // Не раскрываем адрес сокета, реквизиты роли или сообщение сервера.
            return false;
        }
        catch (OperationCanceledException) when (!request.IsCancellationRequested)
        {
            return false;
        }
        catch (TimeoutException)
        {
            return false;
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (_source is not null)
        {
            await _source.DisposeAsync();
        }
    }
}
