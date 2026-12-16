using Microsoft.EntityFrameworkCore;
using MiGO.Stand;
using MiGO.Stand.Migrations;
using Npgsql;

const string migratorRole = "migo_migrator";

var describeCatalog = args is ["--describe-catalog"];
if (args is ["--describe"] || describeCatalog)
{
    // Описание состава без попытки соединения (OpenConnection / Migrate здесь не вызываются).
    await using var descriptor = describeCatalog
        ? (DbContext)new CatalogMigrationContext(new DbContextOptionsBuilder<CatalogMigrationContext>()
            .UseNpgsql(options => options.MigrationsHistoryTable(CatalogBaseline.History, "migo_meta")).Options)
        : new StandMigrationContext(new DbContextOptionsBuilder<StandMigrationContext>()
            .UseNpgsql(options => options.MigrationsHistoryTable("__EFMigrationsHistory", "migo_meta")).Options);
    var expected = describeCatalog ? CatalogBaseline.Id : StandBaseline.Id;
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
var socket = StandSocket.Find(catalog ? args[1] : args.Length == 1 ? args[0] : null);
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
        """, connection))
    {
        identity.Parameters.AddWithValue("run", socket.Run);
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

    stage = catalog ? "применение каталога" : "применение технической версии";
    // EF использует то же уже открытое выделенное соединение без пула/повторов роли.
    await using var context = catalog
        ? (DbContext)new CatalogMigrationContext(new DbContextOptionsBuilder<CatalogMigrationContext>()
            .UseNpgsql(connection, postgres => postgres.MigrationsHistoryTable(CatalogBaseline.History, "migo_meta")).Options)
        : new StandMigrationContext(new DbContextOptionsBuilder<StandMigrationContext>()
            .UseNpgsql(connection, postgres => postgres.MigrationsHistoryTable("__EFMigrationsHistory", "migo_meta")).Options);
    var expected = catalog ? CatalogBaseline.Id : StandBaseline.Id;
    await context.Database.MigrateAsync(deadline.Token);
    if (!(await context.Database.GetAppliedMigrationsAsync(deadline.Token)).SequenceEqual([expected]))
    {
        throw new InvalidOperationException();
    }

    Console.WriteLine(catalog ? "Каталог подтверждён." : "Техническая baseline подтверждена.");
    return 0;
}
catch (Exception error) when (error is NpgsqlException or InvalidOperationException or
                              OperationCanceledException or TimeoutException)
{
    Console.Error.WriteLine($"Мигратор: отказ, этап «{stage}».");
    // Для частной репетиции отличаем откат по CHECK от ошибок подключения, без сообщения SQL-сервера.
    if (catalog && error is PostgresException postgresError)
    {
        Console.Error.WriteLine($"Каталог: SQLSTATE {postgresError.SqlState}.");
    }
    return 1;
}
