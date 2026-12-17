using Microsoft.EntityFrameworkCore;
using MiGO.Stand;
using MiGO.Stand.Migrations;
using Npgsql;

const string migratorRole = "migo_migrator";

var profile = args switch
{
    ["--describe-catalog"] or ["--catalog", _] => "catalog",
    ["--describe-session-store"] or ["--session-store", _] => "sessions",
    ["--describe-booking-ledger"] or ["--booking-ledger", _] => "booking",
    ["--describe-booking-confirm"] or ["--booking-confirm", _] => "confirm",
    ["--describe-effective-availability"] or ["--effective-availability", _] => "availability",
    ["--describe-booking-hold"] or ["--booking-hold", _] => "hold",
    _ => "stand",
};
var contract = profile switch
{
    "catalog" => (CatalogBaseline.Id, CatalogBaseline.History, "применение каталога", "Каталог подтверждён.", "Каталог"),
    "sessions" => (SessionStoreBaseline.Id, SessionStoreBaseline.History, "применение внутреннего хранилища сессий",
        "Внутренняя версия хранилища сессий подтверждена.", "Сессии"),
    "booking" => (BookingLedgerBaseline.Id, BookingLedgerBaseline.History, "применение внутренней книги бронирования",
        "Внутренняя версия книги бронирования подтверждена.", "Книга"),
    "confirm" => (ConfirmLedgerBaseline.Id, ConfirmLedgerBaseline.History, "применение внутреннего подтверждения бронирования",
        "Внутренняя версия подтверждения бронирования подтверждена.", "Подтверждение"),
    "availability" => (AvailabilityPolicyBaseline.Id, AvailabilityPolicyBaseline.History,
        "применение внутреннего источника доступности", "Внутренняя версия источника доступности подтверждена.", "Доступность"),
    "hold" => (BookingHoldBaseline.Id, BookingHoldBaseline.History, "применение внутреннего удержания",
        "Внутренняя версия удержания подтверждена.", "Удержание"),
    _ => (StandBaseline.Id, "__EFMigrationsHistory", "применение технической версии", "Техническая baseline подтверждена.", ""),
};
var (expected, history, applyStage, success, errorLabel) = contract;
if (args is ["--describe"] or ["--describe-catalog"] or ["--describe-session-store"] or ["--describe-booking-ledger"] or ["--describe-booking-confirm"] or ["--describe-effective-availability"] or ["--describe-booking-hold"])
{
    // Описание состава без попытки открыть соединение или применить миграцию.
    await using var descriptor = CreateContext();
    if (descriptor.Database.HasPendingModelChanges() ||
        !descriptor.Database.GetMigrations().SequenceEqual([expected]))
    {
        Console.Error.WriteLine("Версия не совпадает со снимком EF.");
        return 1;
    }
    Console.WriteLine(expected);
    return 0;
}

var socket = StandSocket.Find(profile != "stand" ? args[1] : args.Length == 1 ? args[0] : null);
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
           AND (NOT @isolatedPg18 OR (inet_server_addr() IS NULL AND inet_client_addr() IS NULL
                AND current_setting('listen_addresses')='' AND current_setting('server_version_num')::int/10000=18))
        """, connection))
    {
        identity.Parameters.AddWithValue("run", socket.Run);
        identity.Parameters.AddWithValue("isolatedPg18", profile is "sessions" or "booking" or "confirm" or "availability" or "hold");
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

    stage = applyStage;
    // EF использует то же проверенное открытое соединение без пула/повторов роли.
    await using var context = CreateContext(connection);
    await context.Database.MigrateAsync(deadline.Token);
    if (!(await context.Database.GetAppliedMigrationsAsync(deadline.Token)).SequenceEqual([expected]))
    {
        throw new InvalidOperationException();
    }

    Console.WriteLine(success);
    return 0;
}
catch (Exception error) when (error is NpgsqlException or InvalidOperationException or
                              OperationCanceledException or TimeoutException)
{
    Console.Error.WriteLine($"Мигратор: отказ, этап «{stage}».");
    // Для частной репетиции отличаем откат по CHECK от ошибок подключения, без сообщения SQL-сервера.
    if (errorLabel.Length != 0 && error is PostgresException postgresError)
    {
        Console.Error.WriteLine($"{errorLabel}: SQLSTATE {postgresError.SqlState}.");
    }
    return 1;
}

DbContext CreateContext(NpgsqlConnection? existing = null) => profile switch
{
    "catalog" => new CatalogMigrationContext(Options<CatalogMigrationContext>(existing)),
    "sessions" => new SessionStoreMigrationContext(Options<SessionStoreMigrationContext>(existing)),
    "booking" => new BookingLedgerMigrationContext(Options<BookingLedgerMigrationContext>(existing)),
    "confirm" => new ConfirmLedgerMigrationContext(Options<ConfirmLedgerMigrationContext>(existing)),
    "availability" => new AvailabilityPolicyMigrationContext(Options<AvailabilityPolicyMigrationContext>(existing)),
    "hold" => new BookingHoldMigrationContext(Options<BookingHoldMigrationContext>(existing)),
    _ => new StandMigrationContext(Options<StandMigrationContext>(existing)),
};

DbContextOptions<T> Options<T>(NpgsqlConnection? existing) where T : DbContext
{
    var builder = new DbContextOptionsBuilder<T>();
    return (existing is null
        ? builder.UseNpgsql(postgres => postgres.MigrationsHistoryTable(history, "migo_meta"))
        : builder.UseNpgsql(existing, postgres => postgres.MigrationsHistoryTable(history, "migo_meta"))).Options;
}
