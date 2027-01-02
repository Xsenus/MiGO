using System.Text.Json;
using MiGO.Api.Modules.LocalClub;
using Xunit;

namespace MiGO.Api.Tests;

public sealed class LocalClubTests
{
    private static readonly DateTimeOffset Noon = new(2026, 12, 22, 12, 0, 0, TimeSpan.FromHours(7));
    private static readonly ClubEntry Visit = new(Guid.NewGuid(), 42, "player", Noon.ToUniversalTime(),
        1, true, 200000, "confirmed", "paid", 2);

    private static ClubCommand Existing(string action) =>
        new(Guid.NewGuid(), action, Visit.Id, Visit.Version, null, null, null, null, null, null);

    [Fact]
    public void CoachCalendarRefundFlagChangesAfterTheExactCutoffWithoutEditingTheLesson()
    {
        var lesson = Visit with { Starts = Noon.AddHours(1).ToUniversalTime(), CoachId = 5 };
        var cutoff = lesson.Starts.AddDays(-1);
        JsonElement View(DateTimeOffset now) =>
            JsonSerializer.SerializeToElement(lesson.Show("coach", now), JsonSerializerOptions.Web);

        var before = View(cutoff.AddSeconds(-1));
        var exact = View(cutoff);
        var after = View(cutoff.AddSeconds(2));
        Assert.Equal("13:00", exact.GetProperty("start").GetString());
        Assert.Equal(before.GetRawText(), exact.GetRawText());
        Assert.True(exact.GetProperty("fullRefund").GetBoolean());
        Assert.False(after.GetProperty("fullRefund").GetBoolean());
        Assert.Equal(exact.EnumerateObject().Count(), after.EnumerateObject().Count());
        foreach (var field in exact.EnumerateObject().Where(field => field.Name != "fullRefund"))
            Assert.Equal(field.Value.GetRawText(), after.GetProperty(field.Name).GetRawText());
    }

    [Fact]
    public void CalendarDistinguishesReleasedRepairsFromUnpaidBookings()
    {
        var now = Noon.AddHours(-2);
        var repair = Visit with { Customer = "admin", Status = "maintenance", Coach = false, Price = 0, Payment = "unpaid" };
        var released = ClubRules.Apply(Existing("cancel"), "admin", repair, now);
        var free = released with { Customer = "guest" };
        var game = released with { Customer = "openplay" };
        bool IsRepair(ClubEntry entry) => JsonSerializer.SerializeToElement(entry.Show("admin", now),
            JsonSerializerOptions.Web).GetProperty("repair").GetBoolean();

        Assert.Equal("cancelled", released.Status);
        Assert.True(IsRepair(repair));
        Assert.True(IsRepair(released));
        Assert.False(IsRepair(free));
        Assert.False(IsRepair(game));
    }

    [Fact]
    public void CompetingBookingsShareOnlyTheirCommonResources()
    {
        var book = new ClubCommand(Guid.NewGuid(), "book", null, null, "2026-12-22", "12:00", 1, true, 200000, null);
        var first = ClubStore.ResourceKeys(null, book);
        var second = ClubStore.ResourceKeys(null, book with { Court = 2 });
        Assert.Equal(2, first.Length);
        Assert.Equal(first[0], Assert.Single(first.Intersect(second)));
        Assert.Equal(first[1], Assert.Single(ClubStore.ResourceKeys(null, book with { Coach = false })));
        Assert.Empty(first.Intersect(ClubStore.ResourceKeys(null, book with { Court = 2, Coach = false })));
        Assert.Empty(first.Intersect(ClubStore.ResourceKeys(null, book with { Start = "13:00" })));
        Assert.Equal(first, ClubStore.ResourceKeys(Visit, Existing("cancel")));
    }

    [Fact]
    public void ReciprocalMovesLockBothEndsInTheSameOrder()
    {
        var move = Existing("move") with { Date = "2026-12-22", Start = "13:00", Court = 3,
            Coach = true, Price = 200000 };
        var other = Visit with { Starts = Visit.Starts.AddHours(1), Court = 3 };
        var keys = ClubStore.ResourceKeys(Visit, move);
        Assert.Equal(4, keys.Length);
        Assert.Equal(keys.Order(), keys);
        Assert.Equal(keys, ClubStore.ResourceKeys(other, move with { Start = "12:00", Court = 1 }));
        Assert.Equal(3, ClubStore.ResourceKeys(Visit, move with { Start = "12:00" }).Length);
    }

    [Fact]
    public void CalendarUsesClubDayWhenThePlayersClockIsAlreadyTomorrow()
    {
        var client = new DateTimeOffset(2027, 1, 1, 1, 30, 0, TimeSpan.FromHours(12));
        var local = ClubRules.Local(client);
        Assert.Equal("2026-12-31", ClubRules.Date(local));
        Assert.Equal("20:30", ClubRules.Time(local));
        Assert.Equal(new DateTimeOffset(2026, 12, 30, 17, 0, 0, TimeSpan.Zero), ClubRules.Midnight(client));
        Assert.Equal("2027-01-01", ClubRules.Date(ClubRules.Local(client.AddHours(3.5))));
    }

    [Theory]
    [InlineData(-1, false)]
    [InlineData(0, true)]
    [InlineData(3599, true)]
    [InlineData(3600, false)]
    public void AttendanceRequiresAdminAndAnActiveSession(int seconds, bool allowed)
    {
        var cmd = Existing("attend");
        Assert.False(cmd.ValidFor("player"));
        Assert.True(cmd.ValidFor("admin"));
        var now = Noon.AddSeconds(seconds);
        Assert.Equal(allowed,Visit.CanAttend(now));
        if (allowed)
        {
            var result = ClubRules.Apply(cmd, "admin", Visit, now);
            Assert.Equal("attended", result.Status);
            Assert.False(result.CanAttend(now));
            Assert.False(result.CanChange(now));
        }
        else Assert.Throws<ClubFailure>(() => ClubRules.Apply(cmd, "admin", Visit, now));
    }

    [Theory]
    [InlineData(86399, "review")]
    [InlineData(86400, "requested")]
    public void SimulatedRefundUsesOriginalStart(int seconds, string state)
    {
        var result = ClubRules.Apply(Existing("cancel"), "player", Visit, Noon.AddSeconds(-seconds));
        Assert.Equal(state, result.Payment);
        Assert.Equal("cancelled", result.Status);
        Assert.Equal(3, result.Version);
    }

    [Fact]
    public void PaidTransferCannotChangePrice()
    {
        var cmd = Existing("move") with { Date = "2026-12-23", Start = "17:00", Court = 3,
            Coach = true, Price = 260000 };
        Assert.Equal("stale", Assert.Throws<ClubFailure>(
            () => ClubRules.Apply(cmd, "player", Visit, Noon.AddHours(-1))).Code);
        Assert.Equal(120000, ClubRules.Price(Noon.AddHours(4)));
        Assert.Equal(180000, ClubRules.Price(Noon.AddHours(5)));
    }

    [Fact]
    public void ClientCalendarCanRequireSignInButCannotSelectAnAccountOrStoragePartition()
    {
        var options = JsonSerializerOptions.Web;
        var demo = JsonSerializer.Deserialize<ClubRequest>("""{"actor":"player"}""", options);
        var signed = JsonSerializer.Deserialize<ClubRequest>("""{"actor":"guest","requireClient":true}""", options);
        Assert.False(demo!.RequireClient);
        Assert.True(signed!.RequireClient);
        foreach (var field in new[] { "accountId", "clientPartition", "calendarPartition" })
            Assert.Throws<JsonException>(() => JsonSerializer.Deserialize<ClubRequest>(
                $$"""{"actor":"player","requireClient":true,"{{field}}":"{{Guid.NewGuid()}}"}""", options));
    }

    [Fact]
    public void CannotSupplyScopeOrGrantInRequest()
    {
        var options = new JsonSerializerOptions(JsonSerializerDefaults.Web);
        Assert.Throws<JsonException>(() => JsonSerializer.Deserialize<ClubRequest>(
            """{"actor":"player","tenant":2}""", options));
        Assert.Throws<JsonException>(() => JsonSerializer.Deserialize<ClubRequest>(
            """{"actor":"player","command":{"venue":2}}""", options));
        Assert.False(Existing("pay").ValidFor("admin"));
        Assert.False(Existing("cancel").ValidFor("coach"));
        Assert.False((Existing("cancel") with { Customer = "guest" }).ValidFor("player"));
    }
}
