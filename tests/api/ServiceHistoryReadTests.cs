using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using MiGO.Api.Modules.Access;
using MiGO.Api.Modules.Booking;
using Xunit;

namespace MiGO.Api.Tests;

public sealed class ServiceHistoryReadTests
{
    private static readonly Guid Venue = Guid.NewGuid(), Court = Guid.NewGuid(), Number = Guid.NewGuid();
    private const string Zone = "Europe/Berlin";
    private static readonly VerifiedVenueCalendarContext Actor = new("fixture-a",
        new(Guid.NewGuid(), new(Guid.NewGuid(), Guid.NewGuid())));
    private static readonly HistoryVenue Site = new(Actor.Session.Scope.TenantId, Venue, "Берлин", Zone, [Court]);
    private static readonly DateTimeOffset Start = new DateTimeOffset(2044, 1, 15, 9, 5, 0,
        TimeSpan.FromHours(1)).AddTicks(10);
    private static readonly ServiceHistoryEntry Entry = new(Venue, Number, Court, Guid.NewGuid(), Start,
        Start.AddMinutes(45), Zone, "XXX", long.MaxValue);

    private sealed class Reader(ServiceHistoryEntry? entry) : IServiceHistoryAccess
    {
        internal readonly List<ServiceHistoryQuery> Calls = [];
        internal Guid[]? Allowed = [Venue];
        public ValueTask<Guid[]?> AllowedAsync(VerifiedVenueCalendarContext actor, HistoryVenue[] candidates, CancellationToken ct)
        {
            Assert.All(candidates, v => Assert.Equal(actor.Session.Scope.TenantId, v.Tenant));
            return ValueTask.FromResult(Allowed);
        }
        public ValueTask<ServiceHistoryLookup> LookupAsync(VerifiedVenueCalendarContext actor, ServiceHistoryQuery query,
            CancellationToken ct)
        {
            Assert.Equal(Actor, actor);
            Calls.Add(query);
            return ValueTask.FromResult(new ServiceHistoryLookup(entry));
        }
    }

    private static JsonElement ByTime => JsonSerializer.SerializeToElement(new object[] { 1, "2044-01-15T09:05:00.000001+01:00" });
    private static JsonElement ByNumber => JsonSerializer.SerializeToElement(new[] { Number });

    [Fact]
    public async Task MapsOnlyTheOriginalReceiptAndPreservesPrecision()
    {
        var reader = new Reader(Entry);
        var read = new ServiceHistoryRead(reader, Site);
        var result = await read.FindAsync(Actor, ByTime, default);
        Assert.Equal(new ServiceHistoryRead.Summary(Number, 1, true, "2044-01-15T09:05:00.000001+01:00",
            "2044-01-15T09:50:00.000001+01:00", Zone, "XXX", "9223372036854775807"), result?.Receipt);
        Assert.Equal(result, await read.FindAsync(Actor, ByNumber, default));
        Assert.Equal(new ServiceHistoryQuery(Venue, null, Court, Start) { Site = Site }, reader.Calls[0]);
        Assert.Equal(new ServiceHistoryQuery(Venue, Number, null, null) { Site = Site }, reader.Calls[1]);
    }

    [Fact]
    public async Task NoImplicitIdentityOrTimeNormalization()
    {
        var reader = new Reader(Entry);
        var read = new ServiceHistoryRead(reader, Site);
        object[] cases = [new { venue = Venue, booking = Number }, new[] { Guid.Empty }, new[] { Number, Venue },
            new object[] { 1, "2044-01-15T09:05:00.000001Z" }, new object[] { 1, "2044-01-15T09:05:00.000001-00:00" },
            new object[] { 2, "2044-01-15T09:05:00.000001+01:00" }, new object[] { 1, "09:05", Venue }];
        foreach (var value in cases)
            Assert.Null(await read.FindAsync(Actor, JsonSerializer.SerializeToElement(value), default));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            read.FindAsync(Actor, ByTime, new CancellationToken(true)).AsTask());
        Assert.Empty(reader.Calls);
    }

    [Fact]
    public async Task ResolverFailureIsDifferentFromAnEmptyReceipt()
    {
        // Reserve a loopback port without listening. No real database, credentials or fixed endpoint.
        using var reserved = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        reserved.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        var port = ((IPEndPoint)reserved.LocalEndPoint!).Port;
        var local = $"Host=127.0.0.1;Port={port};Timeout=1;Pooling=false;Username=fixture;Database=fixture";
        await using var resolver = Npgsql.NpgsqlDataSource.Create(local);
        await using var reader = Npgsql.NpgsqlDataSource.Create(local);
        var history = new PostgresServiceBookingHistory(resolver, reader);
        var read = new ServiceHistoryRead(history, Site);
        var failure = await read.FindAsync(Actor, ByNumber, default);
        Assert.NotNull(failure);
        Assert.Null(failure.Receipt);
        Assert.True(failure.Unavailable);
        Assert.NotEqual(new ServiceHistoryRead.Reply(null), failure);
        Assert.Equal("""{"receipt":null}""", JsonSerializer.Serialize(failure, JsonSerializerOptions.Web));
    }

    [Fact]
    public async Task UnavailableOrInconsistentCannotReturnPartialFields()
    {
        ServiceHistoryEntry?[] cases = [null, Entry with { Venue = Guid.NewGuid() }, Entry with { Court = Guid.NewGuid() },
            Entry with { Currency = "RUB" }, Entry with { End = Start }, Entry with { Zone = "UTC" },
            Entry with { Start = Start.ToUniversalTime() }, Entry with { MinorUnits = -1 }];
        foreach (var value in cases)
        {
            var read = new ServiceHistoryRead(new Reader(value), Site);
            Assert.Equal(new ServiceHistoryRead.Reply(null), await read.FindAsync(Actor, ByTime, default));
        }
        var other = new ServiceHistoryRead(new Reader(Entry with { Booking = Guid.NewGuid() }), Site);
        Assert.Equal(new ServiceHistoryRead.Reply(null), await other.FindAsync(Actor, ByNumber, default));
    }

    [Fact]
    public async Task DirectoryKeepsIdenticalVenueAndCourtIdsSeparateAcrossClubsAndPeople()
    {
        var reader = new Reader(Entry);
        var other = Actor with { Session = Actor.Session with { Scope = new(Guid.NewGuid(), Actor.Session.Scope.AccountId) } };
        var staff = Actor with { Session = Actor.Session with { Scope = new(Site.Tenant, Guid.NewGuid()) } };
        var otherSite = Site with { Tenant = other.Session.Scope.TenantId, Name = "Другой клуб", Zone = "UTC" };
        var second = Site with { Venue = Guid.NewGuid(), Name = "Новосибирск", Courts = [Guid.NewGuid()] };
        var directory = new ServiceHistoryDirectory(reader, [Site, otherSite, second]);
        var first = Assert.Single((await directory.ListAsync(Actor, default))!);
        var b = Assert.Single((await directory.ListAsync(other, default))!);
        var colleague = Assert.Single((await directory.ListAsync(staff, default))!);
        Assert.NotEqual(first.Key, b.Key);
        Assert.NotEqual(first.Key, colleague.Key);
        Assert.NotEqual(first.Context, b.Context);
        Assert.NotEqual(first.Context, colleague.Context);
        Assert.Null((await directory.FindAsync(Actor, first.Context, ByNumber, default))!.Receipt);
        Assert.Equal("Другой клуб", b.Name);
        Assert.Equal(1, first.Courts);
        Assert.Null((await directory.FindAsync(other, first.Key, ByNumber, default))!.Receipt);
        Assert.Null((await directory.FindAsync(staff, first.Key, ByTime, default))!.Receipt);
        Assert.Empty(reader.Calls);
        reader.Allowed = [second.Venue, Venue];
        Assert.Equal(new[] { Site.Name, second.Name }, (await directory.ListAsync(Actor, default))!.Select(s => s.Name));
        Assert.Equal(Number, (await directory.FindAsync(Actor, first.Key, ByTime, default))!.Receipt!.Booking);
        Assert.Equal(Venue, Assert.Single(reader.Calls).Site!.Venue);
        Assert.Empty((await directory.ListAsync(default, default))!);
    }

    [Fact]
    public async Task OnlyTheSameAssignmentAndLocalClockKeepTheFormWhenCourtNumbersChange()
    {
        var second = Guid.NewGuid();
        var reader = new Reader(Entry);
        async Task<ServiceHistoryDirectory.Site> Read(VerifiedVenueCalendarContext actor, HistoryVenue venue)
        {
            reader.Allowed = [venue.Venue];
            return Assert.Single((await new ServiceHistoryDirectory(reader, [venue]).ListAsync(actor, default))!);
        }
        var original = Site with { Courts = [Court, second] };
        var before = await Read(Actor, original);
        foreach (var version in new[] { Site, original with { Courts = [second, Court] },
            original with { Courts = [Court, Guid.NewGuid()] } })
        {
            var changed = await Read(Actor, version);
            Assert.NotEqual(before.Key, changed.Key);
            Assert.Equal(before.Context, changed.Context);
        }
        var foreign = Actor with { Session = Actor.Session with { Scope = new(Guid.NewGuid(), Actor.Session.Scope.AccountId) } };
        Assert.NotEqual(before.Context, (await Read(foreign, original with { Tenant = foreign.Session.Scope.TenantId })).Context);
        foreach (var version in new[] { original with { Zone = "UTC" }, original with { Name = "Новый зал" },
            original with { Venue = Guid.NewGuid() } })
            Assert.NotEqual(before.Context, (await Read(Actor, version)).Context);
        Assert.Empty(reader.Calls);
    }

    [Fact]
    public async Task ReloadKeepsIdenticalSelectionsButNeverReinterpretsAnOldCourtNumber()
    {
        var second = Guid.NewGuid();
        var original = Site with { Courts = [Court, second] };
        var reader = new Reader(Entry);
        async Task<Guid> Selection(HistoryVenue site) =>
            Assert.Single((await new ServiceHistoryDirectory(reader, [site]).ListAsync(Actor, default))!).Key;
        var key = await Selection(original);
        Assert.Equal(key, await Selection(original with { Courts = [Court, second] }));
        foreach (var changed in new[] { original with { Name = "Новая площадка" }, original with { Zone = "UTC" },
            Site, original with { Courts = [second, Court] }, original with { Courts = [Court, Guid.NewGuid()] } })
        {
            var reloaded = new ServiceHistoryDirectory(reader, [changed]);
            Assert.NotEqual(key, await Selection(changed));
            Assert.Null((await reloaded.FindAsync(Actor, key, ByTime, default))!.Receipt);
            Assert.Null((await reloaded.FindAsync(Actor, key, ByNumber, default))!.Receipt);
        }
        Assert.Empty(reader.Calls);
        var reordered = original with { Courts = [second, Court] };
        var current = new ServiceHistoryDirectory(reader, [reordered]);
        var currentKey = await Selection(reordered);
        var receipt = await current.FindAsync(Actor, currentKey, ByNumber, default);
        Assert.Equal(2, receipt!.Receipt!.Court);
        var time = JsonSerializer.SerializeToElement(new object[] { 2, "2044-01-15T09:05:00.000001+01:00" });
        Assert.Equal(receipt, await current.FindAsync(Actor, currentKey, time, default));
        Assert.Equal(Court, reader.Calls[1].Court);
    }

    [Fact]
    public async Task RenumberingChangesOnlyTheDisplayedCourtOfTheOriginalPricedReceipt()
    {
        var second = Guid.NewGuid();
        var reader = new Reader(Entry with { MinorUnits = 1100 });
        var original = new ServiceHistoryDirectory(reader, [Site with { Courts = [Court, second] }]);
        var firstKey = Assert.Single((await original.ListAsync(Actor, default))!).Key;
        var before = Assert.IsType<ServiceHistoryRead.Summary>(
            (await original.FindAsync(Actor, firstKey, ByTime, default))?.Receipt);
        Assert.Equal(1, before.Court);
        Assert.Equal("1100", before.MinorUnits);
        Assert.Equal("XXX", before.Currency);

        var current = new ServiceHistoryDirectory(reader, [Site with { Courts = [second, Court] }]);
        var key = Assert.Single((await current.ListAsync(Actor, default))!).Key;
        Assert.NotEqual(firstKey, key);
        Assert.Null((await current.FindAsync(Actor, key, ByTime, default))!.Receipt);
        var expected = before with { Court = 2 };
        var time = JsonSerializer.SerializeToElement(new object[] { 2, before.Start });
        Assert.Equal(expected, (await current.FindAsync(Actor, key, ByNumber, default))?.Receipt);
        Assert.Equal(expected, (await current.FindAsync(Actor, key, time, default))?.Receipt);
    }

    [Fact]
    public async Task ServerCatalogSurvivesRestartWithoutGivingTheFileAuthority()
    {
        var reader = new Reader(Entry);
        var other = Actor with { Session = Actor.Session with { Scope = new(Guid.NewGuid(), Actor.Session.Scope.AccountId) } };
        var second = Guid.NewGuid();
        var data = JsonSerializer.SerializeToUtf8Bytes(new
        {
            version = 1,
            venues = new[]
            {
                new { tenant = Site.Tenant, venue = Venue, name = Site.Name, zone = Zone, courts = new[] { second, Court } },
                new { tenant = other.Session.Scope.TenantId, venue = Venue, name = "Запад", zone = "UTC", courts = new[] { Court } }
            }
        });
        ServiceHistoryDirectory Reload()
        {
            using var source = new MemoryStream(data);
            return ServiceHistoryCatalog.Load(reader, source);
        }
        var original = Assert.Single((await Reload().ListAsync(Actor, default))!);
        var reopened = Reload();
        Assert.Equal(original, Assert.Single((await reopened.ListAsync(Actor, default))!));
        var foreign = Assert.Single((await reopened.ListAsync(other, default))!);
        Assert.Equal("Запад", foreign.Name);
        Assert.Null((await reopened.FindAsync(Actor, foreign.Key, ByNumber, default))!.Receipt);
        Assert.Equal(2, (await reopened.FindAsync(Actor, original.Key, ByNumber, default))!.Receipt!.Court);
        Assert.Single(reader.Calls);
        reader.Allowed = [];
        Assert.Empty((await reopened.ListAsync(Actor, default))!);
        reader.Allowed = null;
        Assert.Null(await reopened.ListAsync(Actor, default));
    }

    [Fact]
    public void InvalidCatalogNeverPublishesAPartialList()
    {
        var reader = new Reader(Entry);
        var row = JsonSerializer.Serialize(new { tenant = Site.Tenant, venue = Venue, name = "West", zone = "UTC", courts = new[] { Court } });
        var valid = "{\"version\":1,\"venues\":[" + row + "]}";
        foreach (var invalid in new[]
        {
            "", "null", "{}", valid[..^1], valid + valid, valid.Replace(":1,", ":2,"),
            valid.Replace(":1,", ":1,\"version\":1,"), valid.Replace(":1,", ":1,\"actor\":\"admin\","),
            valid.Replace(row, ""), valid.Replace(row, "null"), valid.Replace(row, row + "," + row),
            valid.Replace("West", " West"), valid.Replace("West", "W\\u0000est"), valid.Replace("West", new string('w', 81)),
            valid.Replace("UTC", "local"), valid.Replace(Court.ToString(), Guid.Empty.ToString()),
            valid.Replace(Court.ToString(), "bad"), valid.Replace(row, row + ",null"),
            valid.Replace("\"name\":", "\"name\":\"other\",\"name\":"),
            valid.Replace("\"courts\":", "\"grants\":[1],\"courts\":")
        })
        {
            using var source = new MemoryStream(System.Text.Encoding.UTF8.GetBytes(invalid));
            Assert.Throws<InvalidDataException>(() => ServiceHistoryCatalog.Load(reader, source));
        }
        using var tooLarge = new MemoryStream(new byte[512 * 1024 + 1]);
        Assert.Throws<InvalidDataException>(() => ServiceHistoryCatalog.Load(reader, tooLarge));
        Assert.Equal(0, tooLarge.Position);
        using var partial = new MemoryStream(System.Text.Encoding.UTF8.GetBytes(" " + valid)) { Position = 1 };
        Assert.Throws<InvalidDataException>(() => ServiceHistoryCatalog.Load(reader, partial));
    }

    [Fact]
    public async Task DirectoryRejectsAmbiguousConfigurationAndInconsistentReplies()
    {
        var reader = new Reader(Entry);
        var other = Site with { Venue = Guid.NewGuid(), Courts = [Guid.NewGuid()] };
        foreach (var duplicate in new[] { Site, other, other with { Name = "2", Courts = [Court] },
            other with { Name = "2", Courts = [Guid.Empty] }, other with { Name = "" } })
            Assert.Throws<ArgumentException>(() => new ServiceHistoryDirectory(reader, [Site, duplicate]));
        var directory = new ServiceHistoryDirectory(reader, [Site]);
        foreach (var result in new Guid[]?[] { null, [Venue, Venue], [Guid.NewGuid()] })
        {
            reader.Allowed = result;
            Assert.Null(await directory.ListAsync(Actor, default));
        }
        reader.Allowed = [];
        Assert.Empty((await directory.ListAsync(Actor, default))!);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            directory.ListAsync(Actor, new CancellationToken(true)).AsTask());
    }
}
