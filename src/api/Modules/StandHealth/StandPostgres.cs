using Npgsql;

namespace MiGO.Api.Modules.StandHealth;

internal sealed class StandPostgres : IAsyncDisposable
{
    private const string Probe = """
        SELECT current_database() = 'migo_stand'
           AND current_user = 'migo_api'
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

    internal StandPostgres(IConfiguration configuration)
    {
        var directory = configuration["MiGO:Stand:SocketDirectory"];
        var password = configuration["MiGO:Stand:DatabasePassword"];

        // Только одноразовый Unix-сокет и фиксированная роль. Здесь нет клиентского DSN или TCP.
        if (!IsPrivateStandPath(directory) ||
            password is null || password.Length != 48 || !password.All(char.IsAsciiHexDigitLower))
        {
            return;
        }

        var connection = new NpgsqlConnectionStringBuilder
        {
            Host = directory,
            Port = 5432,
            Database = "migo_stand",
            Username = "migo_api",
            Password = password,
            SslMode = SslMode.Disable,
            Timeout = 1,
            CommandTimeout = 1,
            MaxPoolSize = 4,
            IncludeErrorDetail = false,
        };
        _source = NpgsqlDataSource.Create(connection.ConnectionString);
    }

    internal async Task<bool> IsReady(CancellationToken request)
    {
        if (_source is null)
        {
            return false;
        }

        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(request);
        deadline.CancelAfter(TimeSpan.FromSeconds(2));
        try
        {
            await using var connection = await _source.OpenConnectionAsync(deadline.Token);
            await using var probe = new NpgsqlCommand(Probe, connection);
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

    private static bool IsPrivateStandPath(string? path)
    {
        if (!OperatingSystem.IsLinux() || path is null || !Path.IsPathFullyQualified(path))
        {
            return false;
        }

        try
        {
            var info = new DirectoryInfo(path);
            var suffix = info.Name.StartsWith("migo-stand-", StringComparison.Ordinal)
                ? info.Name["migo-stand-".Length..] : "";
            return suffix.Length > 0 && suffix.All(character => char.IsAsciiLetterOrDigit(character) ||
                       character is '-' or '_') &&
                   string.Equals(info.Parent?.FullName, Path.TrimEndingDirectorySeparator(Path.GetTempPath()),
                       StringComparison.Ordinal) &&
                   info.Exists && info.LinkTarget is null &&
                   File.GetUnixFileMode(info.FullName) == (UnixFileMode.UserRead |
                       UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException)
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
