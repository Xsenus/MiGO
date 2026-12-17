using Microsoft.EntityFrameworkCore;
using MiGO.Stand;
using MiGO.Stand.Migrations;
using Npgsql;

const string migratorRole = "migo_migrator";

var describeCatalog = args is ["--describe-catalog"];
var describeSessions = args is ["--describe-session-store"];
if (args is ["--describe"] || describeCatalog || describeSessions)
{
    // Описание состава без попытки соединения (OpenConnection / Migrate здесь не вызываются).
    await using var descriptor = describeCatalog
        ? (DbContext)new CatalogMigrationContext(new DbContextOptionsBuilder<CatalogMigrationContext>()
            .UseNpgsql(options => options.MigrationsHistoryTable(CatalogBaseline.History, "migo_meta")).Options)
        : describeSessions
            ? (DbContext)new SessionStoreMigrationContext(new DbContextOptionsBuilder<SessionStoreMigrationContext>()
                .UseNpgsql(options => options.MigrationsHistoryTable(SessionStoreBaseline.History, "migo_meta")).Options)
            : new StandMigrationContext(new DbContextOptionsBuilder<StandMigrationContext>()
            .UseNpgsql(options => options.MigrationsHistoryTable("__EFMigrationsHistory", "migo_meta")).Options);
    var expected = describeCatalog ? CatalogBaseline.Id : describeSessions ? SessionStoreBaseline.Id : StandBaseline.Id;
    if (descriptor.Database.HasPendingModelChanges() ||
        !descriptor.Database.GetMigrations().SequenceEqual([expected]))
    {
        Console.Error.WriteLine("Версия не совпадает со снимком EF.");
        return 1;
    }

    Console.WriteLine(expected);
    return 0;
}

var catalog = args is ["--catalog", _];
var sessions = args is ["--session-store", _];
var socket = StandSocket.Find(catalog || sessions ? args[1] : args.Length == 1 ? args[0] : null);
if (socket is null || !Console.IsInputRedirected)
{
    Console.Error.WriteLine("Нужен частный сокет одноразового стенда и пароль через stdin.");
    return 2;
}

// Пароль мигратора не читается из окружения или аргументов и не печатается.
var password = await Console.In.ReadLineAsync();
if (password is null || !StandSocket.IsPassword(password))
{
    Console.Error.WriteLine("Не получены одноразовые реквизиты мигратора.");
    return 2;
}

var stage = "соединение";
using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
try
{
    var connectionString = new NpgsqlConnectionStringBuilder
    {
        Host = socket.Path,
        Port = StandSocket.Port,
        Database = StandSocket.Database,
        Username = migratorRole,
        Password = password,
        Pooling = false,
        SslMode = SslMode.Disable,
        Timeout = 2,
        CommandTimeout = 3,
        IncludeErrorDetail = false,
    };
    await using var connection = new NpgsqlConnection(connectionString.ConnectionString);
    await connection.OpenAsync(deadline.Token);

    stage = "проверка идентичности кластера и исходной роли";
    await using (var identity = new NpgsqlCommand("""
        SELECT current_database() = 'migo_stand'
           AND session_user = 'migo_migrator' AND current_user = session_user
           AND current_setting('migo.stand_run', true) = @run
           AND (NOT @sessions OR (inet_server_addr() IS NULL AND inet_client_addr() IS NULL
                AND current_setting('listen_addresses')='' AND current_setting('server_version_num')::int/10000=18))
        """, connection))
    {
        identity.Parameters.AddWithValue("run", socket.Run);
        identity.Parameters.AddWithValue("sessions", sessions);
        if (await identity.ExecuteScalarAsync(deadline.Token) is not true)
        {
            throw new InvalidOperationException();
        }
    }

    stage = "переключение на владельца";
    await using (var selectOwner = new NpgsqlCommand("SET ROLE migo_owner", connection))
    {
        await selectOwner.ExecuteNonQueryAsync(deadline.Token);
    }

    stage = catalog ? "применение каталога" : sessions ? "применение внутреннего хранилища сессий" : "применение технической версии";
    // EF использует то же уже открытое выделенное соединение без пула/повторов роли.
    await using var context = catalog
        ? (DbContext)new CatalogMigrationContext(new DbContextOptionsBuilder<CatalogMigrationContext>()
            .UseNpgsql(connection, postgres => postgres.MigrationsHistoryTable(CatalogBaseline.History, "migo_meta")).Options)
        : sessions
            ? (DbContext)new SessionStoreMigrationContext(new DbContextOptionsBuilder<SessionStoreMigrationContext>()
                .UseNpgsql(connection, postgres => postgres.MigrationsHistoryTable(SessionStoreBaseline.History, "migo_meta")).Options)
            : new StandMigrationContext(new DbContextOptionsBuilder<StandMigrationContext>()
            .UseNpgsql(connection, postgres => postgres.MigrationsHistoryTable("__EFMigrationsHistory", "migo_meta")).Options);
    var expected = catalog ? CatalogBaseline.Id : sessions ? SessionStoreBaseline.Id : StandBaseline.Id;
    await context.Database.MigrateAsync(deadline.Token);
    if (!(await context.Database.GetAppliedMigrationsAsync(deadline.Token)).SequenceEqual([expected]))
    {
        throw new InvalidOperationException();
    }

    Console.WriteLine(catalog ? "Каталог подтверждён." : sessions ? "Внутренняя версия хранилища сессий подтверждена." :
        "Техническая baseline подтверждена.");
    return 0;
}
catch (Exception error) when (error is NpgsqlException or InvalidOperationException or
                              OperationCanceledException or TimeoutException)
{
    Console.Error.WriteLine($"Мигратор: отказ, этап «{stage}».");
    // Для частной репетиции отличаем откат по CHECK от ошибок подключения, без сообщения SQL-сервера.
    if ((catalog || sessions) && error is PostgresException postgresError)
    {
        Console.Error.WriteLine($"{(catalog ? "Каталог" : "Сессии")}: SQLSTATE {postgresError.SqlState}.");
    }
    return 1;
}
