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
    ["--describe-hold-promotion"] or ["--hold-promotion", _] => "promotion",
    ["--describe-hold-holder"] or ["--hold-holder", _] => "holder",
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
    "promotion" => (BookingHoldPromotion.Id, BookingHoldPromotion.History, "применение внутреннего перехода удержания",
        "Внутренняя версия перехода удержания подтверждена.", "Переход удержания"),
    "holder" => (BookingHoldHolder.Id, BookingHoldHolder.History, "применение внутренней идентичности держателя",
        "Внутренняя версия держателя подтверждена.", "Держатель"),
    _ => (StandBaseline.Id, "__EFMigrationsHistory", "применение технической версии", "Техническая baseline подтверждена.", ""),
};
var (expected, history, applyStage, success, errorLabel) = contract;
if (args is ["--describe"] or ["--describe-catalog"] or ["--describe-session-store"] or ["--describe-booking-ledger"] or ["--describe-booking-confirm"] or ["--describe-effective-availability"] or ["--describe-booking-hold"] or ["--describe-hold-promotion"] or ["--describe-hold-holder"])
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
        identity.Parameters.AddWithValue("isolatedPg18", profile is "sessions" or "booking" or "confirm" or "availability" or "hold" or "promotion" or "holder");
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

    if (profile is "confirm" or "hold" or "promotion" or "holder")
    {
        stage = "сериализация opt-in D4/D6";
        // Эти версии живут в разных EF history. Не пулится: session lock удерживается этим же
        // подтверждённым соединением до конца EF Up/отката, а не только во время проверки порядка.
        await using var gate = new NpgsqlCommand("""
            SET lock_timeout='2500ms';
            SELECT pg_catalog.pg_advisory_lock(184161054,0)
            """, connection);
        await gate.ExecuteNonQueryAsync(deadline.Token);
    }
    if (profile == "confirm")
    {
        stage = "проверка порядка D4/D6";
        await using var compatible = new NpgsqlCommand("""
            SELECT NOT EXISTS (
                SELECT FROM pg_catalog.pg_constraint
                WHERE conrelid=pg_catalog.to_regclass('migo_booking.booking') AND conname='d6_booking_snapshot_state')
              OR EXISTS (
                SELECT FROM pg_catalog.pg_constraint c
                JOIN pg_catalog.pg_attribute a ON a.attrelid=c.conrelid AND a.attname='required_booking_state'
                JOIN pg_catalog.pg_attrdef d ON d.adrelid=a.attrelid AND d.adnum=a.attnum
                WHERE c.conrelid=pg_catalog.to_regclass('migo_d4_confirm.receipt')
                  AND c.confrelid=pg_catalog.to_regclass('migo_booking.booking') AND c.conname='d6_receipt_requires_confirmed'
                  AND c.convalidated AND c.condeferrable AND c.condeferred
                  AND a.attnotnull AND a.attgenerated='s'
                  AND pg_catalog.pg_get_expr(d.adbin,d.adrelid)=$constant$'confirmed'::text$constant$
                  AND pg_catalog.pg_get_constraintdef(c.oid,false)=
                      'FOREIGN KEY (tenant_id, booking_id, snapshot_id, required_booking_state) REFERENCES migo_booking.booking(tenant_id, id, current_snapshot_id, allocation_state) DEFERRABLE INITIALLY DEFERRED')
            """,connection);
        if (await compatible.ExecuteScalarAsync(deadline.Token) is not true)
            throw new InvalidOperationException();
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
    "promotion" => new BookingHoldPromotionMigrationContext(Options<BookingHoldPromotionMigrationContext>(existing)),
    "holder" => new BookingHoldHolderMigrationContext(Options<BookingHoldHolderMigrationContext>(existing)),
    _ => new StandMigrationContext(Options<StandMigrationContext>(existing)),
};

DbContextOptions<T> Options<T>(NpgsqlConnection? existing) where T : DbContext
{
    var builder = new DbContextOptionsBuilder<T>();
    return (existing is null
        ? builder.UseNpgsql(postgres => postgres.MigrationsHistoryTable(history, "migo_meta"))
        : builder.UseNpgsql(existing, postgres => postgres.MigrationsHistoryTable(history, "migo_meta"))).Options;
}
