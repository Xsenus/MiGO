using System.Text.Json;
using MiGO.Api.Modules.LocalClub;
using Xunit;

namespace MiGO.Api.Tests;

public sealed class QueueLookupTests
{
    private static PlayCommand Seat(string action, string? provider, long fee = 100050) =>
        new(Guid.NewGuid(), action, Guid.NewGuid(), 2, null, null, null, null, null,
            action == "accept" ? Guid.NewGuid() : null, null, fee, null, provider);

    [Theory]
    [InlineData("accept", "tbank")]
    [InlineData("accept", "yookassa")]
    [InlineData("join", "local")]
    [InlineData("join", null)]
    public void TheOriginalSeatChargeIsBoundToTheCommandWithoutRequiringCurrentPaymentOptions(
        string action, string? provider)
    {
        var cmd = Seat(action, provider);
        cmd.Validate("player");
        var seat = Guid.NewGuid();
        var method = provider ?? "local";
        var charge = SeatCharge.Read(cmd, action, 3, seat, 100050, method);
        Assert.Equal(new SeatCharge("RUB", 100050, method), charge);
        var json = JsonSerializer.SerializeToElement(charge, JsonSerializerOptions.Web);
        Assert.Equal(3, json.EnumerateObject().Count());
        Assert.Equal(method, json.GetProperty("provider").GetString());
        Assert.Equal(100050, json.GetProperty("amount").GetInt64());
        Assert.Equal("RUB", json.GetProperty("currency").GetString());
        foreach (var bad in new (string Action, int Version, Guid? Seat, long? Amount, string? Method)[] {
            ("leave", 3, seat, 100050, method), (action, 2, seat, 100050, method),
            (action, 3, null, 100050, method), (action, 3, Guid.Empty, 100050, method),
            (action, 3, seat, null, method), (action, 3, seat, 100000, method),
            (action, 3, seat, 100050, null), (action, 3, seat, 100050, method == "local" ? "tbank" : "local")
        })
            Assert.Equal("inconsistent", Assert.Throws<ClubFailure>(() =>
                SeatCharge.Read(cmd, bad.Action, bad.Version, bad.Seat, bad.Amount, bad.Method)).Code);
    }

    [Fact]
    public void FreeSeatsAndOtherCommandsHaveNoCharge()
    {
        var free = Seat("accept", null, 0);
        var waiting = free with { Action = "wait", Fee = null, Offer = null };
        var id = Guid.NewGuid();
        Assert.Null(SeatCharge.Read(free, "accept", 3, id, 0, null));
        Assert.Null(SeatCharge.Read(waiting, "wait", 3, null, null, null));
        Assert.Throws<ClubFailure>(() => SeatCharge.Read(free, "accept", 3, id, 0, "local"));
        Assert.Throws<ClubFailure>(() => SeatCharge.Read(waiting, "wait", 3, id, 0, null));
        Assert.Throws<ClubFailure>(() => SeatCharge.Read(Seat("join", "unknown"), "join", 3, id, 100050, "unknown"));
    }

    [Theory]
    [InlineData("guest")]
    [InlineData("player")]
    public void AStoredWaitCanBeSubmittedForVerificationWithoutSettingTheWriteField(string actor)
    {
        var run = Guid.NewGuid();
        var wait = new { key = Guid.NewGuid(), action = "wait", id = Guid.NewGuid(), revision = 2 };
        var body = JsonSerializer.SerializeToElement(new { actor, run, requireClient = true, lookup = wait });
        var play = body.Deserialize<PlayRequest>(JsonSerializerOptions.Web)!;
        var line = body.Deserialize<LineRequest>(JsonSerializerOptions.Web)!;
        Assert.Null(play.Command);
        Assert.Null(line.Command);
        Assert.True(play.RequireClient && line.RequireClient);
        Assert.Equal(wait.key, play.Lookup!.Key);
        Assert.Equal(wait.key, line.Lookup!.Key);
        play.ValidateLookup(run);
        line.ValidateLookup(run);

        foreach (var request in new[] { play with { Command = play.Lookup }, play with { RequireClient = false },
                     play with { From = wait.id }, play with { Actor = "admin" }, play with { RequirePublic = true },
                     play with { Lookup = play.Lookup with { Revision = 0 } } })
            Assert.Equal("invalid", Assert.Throws<ClubFailure>(() => request.ValidateLookup(run)).Code);
        foreach (var request in new[] { line with { Command = line.Lookup }, line with { RequireClient = false },
                     line with { Actor = "admin" }, line with { RequirePublic = true },
                     line with { Lookup = line.Lookup with { Id = Guid.Empty } } })
            Assert.Equal("invalid", Assert.Throws<ClubFailure>(() => request.ValidateLookup(run)).Code);
        Assert.Equal("reset", Assert.Throws<ClubFailure>(() => play.ValidateLookup(Guid.NewGuid())).Code);
        Assert.Equal("reset", Assert.Throws<ClubFailure>(() => line.ValidateLookup(Guid.NewGuid())).Code);
    }

    [Fact]
    public void AnAcceptanceWithAFeeCannotBecomeACourtRequestOrAnAdministratorAction()
    {
        var run = Guid.NewGuid();
        var accept = new { key = Guid.NewGuid(), action = "accept", id = Guid.NewGuid(), revision = 2,
            fee = 10000, offer = Guid.NewGuid(), provider = "local" };
        var body = JsonSerializer.SerializeToElement(new { actor = "player", run, requireClient = true, lookup = accept });
        var play = body.Deserialize<PlayRequest>(JsonSerializerOptions.Web)!;
        play.ValidateLookup(run);
        Assert.Throws<JsonException>(() => body.Deserialize<LineRequest>(JsonSerializerOptions.Web));
        var forged = play with { Lookup = play.Lookup! with { Action = "hold", Fee = null, Offer = null, Provider = null } };
        Assert.Equal("denied", Assert.Throws<ClubFailure>(() => forged.ValidateLookup(run)).Code);
    }

    [Theory]
    [InlineData("hold")]
    [InlineData("cancel")]
    public void UnderfillLookupsRequireTheOriginalDecisionShape(string action)
    {
        var run = Guid.NewGuid();
        var body = JsonSerializer.SerializeToElement(new { actor = "admin", run,
            lookup = new { key = Guid.NewGuid(), id = Guid.NewGuid(), action, revision = 3 } });
        var read = body.Deserialize<PlayRequest>(JsonSerializerOptions.Web)!;
        var decision = read.Lookup!;
        read.ValidateLookup(run);
        Assert.Null(read.Command);
        Assert.Null(SeatCharge.Read(decision, action, 4, null, null, null));
        Assert.Equal("reset", Assert.Throws<ClubFailure>(() => read.ValidateLookup(Guid.NewGuid())).Code);
        Assert.Equal("denied", Assert.Throws<ClubFailure>(() =>
            (read with { Actor = "player", RequireClient = true }).ValidateLookup(run)).Code);
        foreach (var invalid in new[] {
            read with { Command = decision }, read with { From = decision.Id },
            read with { RequireClient = true }, read with { RequirePublic = true },
            read with { Actor = "guest" }, read with { Actor = "coach" },
            read with { Lookup = decision with { Action = "create" } },
            read with { Lookup = decision with { Action = "invite" } },
            read with { Lookup = decision with { Action = "wait" } },
            read with { Lookup = decision with { Key = Guid.Empty } },
            read with { Lookup = decision with { Id = null } },
            read with { Lookup = decision with { Revision = 0 } },
            read with { Lookup = decision with { Fee = 1 } } })
            Assert.Equal("invalid", Assert.Throws<ClubFailure>(() => invalid.ValidateLookup(run)).Code);
    }

    [Theory]
    [InlineData("guest")]
    [InlineData("player")]
    public void ManualInvitationLookupBindsTheOriginalTargetAndNomineeInEitherQueue(string nominee)
    {
        var run = Guid.NewGuid();
        var invite = new { key = Guid.NewGuid(), id = Guid.NewGuid(), action = "invite", revision = 3, nominee };
        var body = JsonSerializer.SerializeToElement(new { actor = "admin", run, lookup = invite });
        var play = body.Deserialize<PlayRequest>(JsonSerializerOptions.Web)!;
        var line = body.Deserialize<LineRequest>(JsonSerializerOptions.Web)!;
        play.ValidateLookup(run);
        line.ValidateLookup(run);
        Assert.Null(play.Command);
        Assert.Null(line.Command);
        Assert.Equal(nominee, play.Lookup!.Nominee);
        Assert.Equal(nominee, line.Lookup!.Nominee);
        Assert.Equal("reset", Assert.Throws<ClubFailure>(() => play.ValidateLookup(Guid.NewGuid())).Code);
        Assert.Equal("reset", Assert.Throws<ClubFailure>(() => line.ValidateLookup(Guid.NewGuid())).Code);
        Assert.Equal("denied", Assert.Throws<ClubFailure>(() =>
            (line with { Actor = nominee, RequireClient = true }).ValidateLookup(run)).Code);
        Assert.Equal("denied", Assert.Throws<ClubFailure>(() =>
            (play with { Actor = nominee, RequireClient = true }).ValidateLookup(run)).Code);
        foreach (var bad in new string?[] { null, "", "owner", "admin", "Player", "guest " })
        {
            Assert.Throws<ClubFailure>(() => (line with { Lookup = line.Lookup with { Nominee = bad } }).ValidateLookup(run));
            Assert.Throws<ClubFailure>(() => (play with { Lookup = play.Lookup with { Nominee = bad } }).ValidateLookup(run));
        }
        foreach (var invalid in new[] {
            line with { Command = line.Lookup }, line with { Actor = "coach" },
            line with { RequireClient = true }, line with { RequirePublic = true },
            line with { Lookup = line.Lookup with { Key = Guid.Empty } },
            line with { Lookup = line.Lookup with { Revision = 0 } },
            line with { Lookup = line.Lookup with { Offer = Guid.NewGuid() } },
            line with { Lookup = line.Lookup with { Action = "create" } } })
            Assert.Equal("invalid", Assert.Throws<ClubFailure>(() => invalid.ValidateLookup(run)).Code);
    }

    [Theory]
    [InlineData(true, "manual")]
    [InlineData(false, "fifo")]
    public void CourtQueueCreationLookupRequiresAnOriginalPolicyAndNoAssignedId(bool coach, string order)
    {
        var run = Guid.NewGuid();
        var body = JsonSerializer.SerializeToElement(new { actor = "admin", run,
            lookup = new { key = Guid.NewGuid(), action = "create", date = "2044-01-16", start = "14:00",
                court = 2, coach, policy = new { order, minutes = 15, rejoin = false } } });
        var read = body.Deserialize<LineRequest>(JsonSerializerOptions.Web)!;
        var request = read.Lookup!;
        read.ValidateLookup(run);
        Assert.Null(read.Command);
        Assert.Null(request.Id);
        Assert.Throws<JsonException>(() => body.Deserialize<PlayRequest>(JsonSerializerOptions.Web));
        Assert.Equal("reset", Assert.Throws<ClubFailure>(() => read.ValidateLookup(Guid.NewGuid())).Code);
        Assert.Equal("denied", Assert.Throws<ClubFailure>(() =>
            (read with { Actor = "player", RequireClient = true }).ValidateLookup(run)).Code);
        foreach (var invalid in new[] {
            read with { Command = request }, read with { Actor = "coach" },
            read with { RequireClient = true }, read with { RequirePublic = true },
            read with { Lookup = request with { Nominee = "guest" } },
            read with { Lookup = request with { Id = Guid.NewGuid() } },
            read with { Lookup = request with { Revision = 1 } },
            read with { Lookup = request with { Coach = null } },
            read with { Lookup = request with { Policy = null } },
            read with { Lookup = request with { Policy = new OfferPolicy(order, 0, true) } } })
            Assert.Equal("invalid", Assert.Throws<ClubFailure>(() => invalid.ValidateLookup(run)).Code);
    }

    [Theory]
    [InlineData(true, 6)]
    [InlineData(true, null)]
    [InlineData(false, null)]
    public void GameCreationLookupHasNoAssignedIdAndNoWrite(bool coach, int? coachId)
    {
        var run = Guid.NewGuid();
        var body = JsonSerializer.SerializeToElement(new { actor = "admin", run,
            lookup = new { key = Guid.NewGuid(), action = "create", date = "2044-01-16", start = "14:00",
                court = 2, coach, coachId, shortWindow = false,
                terms = new { minimum = 2, capacity = 4, fee = 75000, cutoffMinutes = 60,
                    seats = new { order = "manual", minutes = 15, rejoin = false } } } });
        var read = body.Deserialize<PlayRequest>(JsonSerializerOptions.Web)!;
        var creation = read.Lookup!;
        read.ValidateLookup(run);
        Assert.Null(read.Command);
        Assert.Null(creation.Id);
        Assert.Null(SeatCharge.Read(creation, "create", 1, null, null, null));
        Assert.Throws<ClubFailure>(() => SeatCharge.Read(creation, "create", 2, null, null, null));
        Assert.Equal("denied", Assert.Throws<ClubFailure>(() =>
            (read with { Actor = "player", RequireClient = true }).ValidateLookup(run)).Code);
        Assert.Equal("reset", Assert.Throws<ClubFailure>(() => read.ValidateLookup(Guid.NewGuid())).Code);
        foreach (var invalid in new[] {
            read with { Command = creation }, read with { From = Guid.NewGuid() },
            read with { RequireClient = true }, read with { RequirePublic = true },
            read with { Lookup = creation with { Id = Guid.NewGuid() } },
            read with { Lookup = creation with { Revision = 1 } },
            read with { Lookup = creation with { Coach = false, CoachId = 6 } },
            read with { Lookup = creation with { Terms = null } },
            read with { Lookup = creation with { Terms = creation.Terms! with { Minimum = 5 } } } })
            Assert.Equal("invalid", Assert.Throws<ClubFailure>(() => invalid.ValidateLookup(run)).Code);
    }
}
