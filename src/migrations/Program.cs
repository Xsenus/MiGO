using Microsoft.EntityFrameworkCore;
using MiGO.Stand;
using MiGO.Stand.Migrations;
using Npgsql;

const string migratorRole = "migo_migrator";

if (args is ["--describe"])
{
    // Описание состава без попытки соединения (OpenConnection / Migrate здесь не вызываются).
    var descriptorOptions = new DbContextOptionsBuilder<StandMigrationContext>()
        .UseNpgsql(options => options.MigrationsHistoryTable("__EFMigrationsHistory", "migo_meta"))
        .Options;
    await using var descriptor = new StandMigrationContext(descriptorOptions);
    if (descriptor.Database.HasPendingModelChanges() ||
        !descriptor.Database.GetMigrations().SequenceEqual([StandBaseline.Id]))
    {
        Console.Error.WriteLine("Техническая baseline не совпадает со снимком EF.");
        return 1;
    }

    Console.WriteLine(StandBaseline.Id);
    return 0;
}

var socket = args.Length == 1 ? StandSocket.Find(args[0]) : null;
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

    stage = "применение технической версии";
    // EF использует то же уже открытое выделенное соединение без пула/повторов роли.
    var options = new DbContextOptionsBuilder<StandMigrationContext>()
        .UseNpgsql(connection, postgres => postgres.MigrationsHistoryTable("__EFMigrationsHistory", "migo_meta"))
        .Options;
    await using var context = new StandMigrationContext(options);
    await context.Database.MigrateAsync(deadline.Token);
    if (!(await context.Database.GetAppliedMigrationsAsync(deadline.Token)).SequenceEqual([StandBaseline.Id]))
    {
        throw new InvalidOperationException();
    }

    Console.WriteLine("Техническая baseline подтверждена.");
    return 0;
}
catch (Exception error) when (error is NpgsqlException or InvalidOperationException or
                              OperationCanceledException or TimeoutException)
{
    Console.Error.WriteLine($"Мигратор: отказ, этап «{stage}».");
    return 1;
}
