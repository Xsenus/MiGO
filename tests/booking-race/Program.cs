using MiGO.Booking.RaceProbe;
using MiGO.Stand;
using Npgsql;

if (args is ["--booking-ledger", var ledgerSocket])
    return await D3BookingLedgerProof.RunAsync(ledgerSocket);

if (args is ["--booking-hold", var holdSocket])
    return await D6BookingHoldProof.RunAsync(holdSocket);

if (args is ["--hold-promotion", var promotionSocket])
    return await D6BookingPromotionProof.RunAsync(promotionSocket);

if (args is ["--replace-revoked-enrolled-hold", var replaceSocket])
    return await D6ReplaceEnrolledProof.RunAsync(replaceSocket);

var socket = args.Length == 1 ? StandSocket.Find(args[0]) : null;
if (socket is null || !Console.IsInputRedirected)
{
    Console.Error.WriteLine("Booking race: нужен собственный Unix-сокет стенда и пароль через stdin.");
    return 2;
}

var password = await Console.In.ReadLineAsync();
if (!StandSocket.IsPassword(password))
{
    Console.Error.WriteLine("Booking race: одноразовый пароль не получен.");
    return 2;
}

// Пароль только для тестового CLI на приватном PG, не в конфигурации приложения/API.
var settings = new NpgsqlConnectionStringBuilder
{
    Host = socket.Path, Database = StandSocket.Database, Port = StandSocket.Port,
    Username = "migo_bootstrap", Password = password,
    SslMode = SslMode.Disable, Pooling = false, Enlist = false,
    Timeout = 5, CommandTimeout = 15, IncludeErrorDetail = false,
};

try
{
    await using var source = NpgsqlDataSource.Create(settings.ConnectionString);
    using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(32));
    await new BookingRaceProof(source, socket.Run).RunAsync(deadline.Token);
    return 0;
}
catch (PostgresException error)
{
    Console.Error.WriteLine($"Booking race: неожиданный SQLSTATE {error.SqlState}.");
    return 1;
}
catch (Exception error) when (error is NpgsqlException or InvalidOperationException or
                              TimeoutException or OperationCanceledException)
{
    Console.Error.WriteLine(error is ProofFailure failure ? failure.Message : $"Booking race: {error.GetType().Name}.");
    return 1;
}
