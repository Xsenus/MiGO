using MiGO.Catalog.PoolProbe;
using MiGO.Stand;
using Npgsql;

var socket = args.Length == 1 ? StandSocket.Find(args[0]) : null;
if (socket is null || !Console.IsInputRedirected)
{
    Console.Error.WriteLine("Проба требует частный сокет одноразового стенда и пароль через stdin.");
    return 2;
}

var password = await Console.In.ReadLineAsync();
if (!StandSocket.IsPassword(password))
{
    Console.Error.WriteLine("Одноразовый пароль роли API не получен.");
    return 2;
}

// Не принимаем DSN, имя роли или адрес извне. Возврат логического соединения не закрывает backend.
var connectionString = new NpgsqlConnectionStringBuilder
{
    Host = socket.Path,
    Port = StandSocket.Port,
    Database = StandSocket.Database,
    Username = "migo_api",
    Password = password,
    Pooling = true,
    MaxPoolSize = 1,
    NoResetOnClose = false,
    Multiplexing = false,
    Enlist = false,
    SslMode = SslMode.Disable,
    IncludeErrorDetail = false,
    Timeout = 2,
    CommandTimeout = 3,
};
await using var source = NpgsqlDataSource.Create(connectionString.ConnectionString);
using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
try
{
    await new CatalogPoolProof(source, socket.Run).RunAsync(deadline.Token);
    return 0;
}
catch (PostgresException error)
{
    Console.Error.WriteLine($"Catalog pool: неожиданный SQLSTATE {error.SqlState}.");
    return 1;
}
catch (Exception error) when (error is NpgsqlException or InvalidOperationException or
                              TimeoutException or OperationCanceledException)
{
    Console.Error.WriteLine(error is ProofFailure failure ? failure.Message : $"Catalog pool: {error.GetType().Name}.");
    return 1;
}
