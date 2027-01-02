using System.Text.Json;
using MiGO.Api.Modules.LocalClub;
using Xunit;

namespace MiGO.Api.Tests;

public sealed class PlayRulesTests
{
    private static readonly DateTimeOffset Start = new(2027, 1, 1, 16, 0, 0, TimeSpan.FromHours(7));
    private static readonly PlayTerms Rules = new(2, 3, 50000, 60, new("fifo", 15, true));

    [Theory]
    [InlineData("fifo", false, false, false)]
    [InlineData("fifo", true, false, true)]
    [InlineData("fifo", false, true, true)]
    [InlineData("fifo", true, true, true)]
    [InlineData("manual", false, false, false)]
    [InlineData("manual", true, false, false)]
    [InlineData("manual", false, true, true)]
    [InlineData("manual", true, true, true)]
    public void WorkerLocksLinesThatCanAdvanceWithoutACommand(string order, bool waiting, bool offer, bool expected)
    {
        var queue = new WaitingList();
        if (waiting) queue.Waiting.Add("guest");
        if (offer) queue.Offer = new(Guid.NewGuid(), "player", Start.AddMinutes(-1));
        var line = new CourtLine(Guid.NewGuid(), 1, Start, 2, true, new(order, 10, false), queue);
        Assert.Equal(expected, line.NeedsDeadlineCheck);
    }

    [Fact]
    public void DeadlineGroupsKeepEveryConnectedCourtAndCoachTogether()
    {
        var choices = (from court in Enumerable.Range(1, 3)
                       from coach in new[] { false, true }
                       select new CourtLine(Guid.NewGuid(), 1, Start, court, coach, Rules.Seats, new())).ToArray();
        var next = choices[1] with { Id = Guid.NewGuid(), Starts = Start.AddHours(1) };
        // All 64 subsets for the first hour, including mixed plain and coached lines.
        // Simulate each missing row in turn. Use the actual claim keys for the oracle.
        for (int mask = 0; mask < 64; mask++)
        {
            var targets = choices.Where((_, i) => (mask & 1 << i) != 0).Append(next).ToArray();
            var groups = CourtDeadlineGroup.Plan(targets.Reverse());
            Assert.Equal(targets.Select(t => t.Id).Order(), groups.SelectMany(g => g.Ids).Order());
            foreach (var group in groups)
            {
                var required = targets.Where(t => group.Ids.Contains(t.Id)).SelectMany(t => t.Keys()).Distinct().Order();
                Assert.Equal(required, group.Courts.Append(group.Gate).Distinct().Order());
                Assert.Equal(required.First(), group.Gate);
            }
            foreach (var missing in targets)
            {
                var blocked = missing.Keys().ToHashSet();
                int count;
                do
                {
                    count = blocked.Count;
                    foreach (var t in targets)
                        if (blocked.Overlaps(t.Keys())) blocked.UnionWith(t.Keys());
                } while (blocked.Count != count);
                var rows = targets.Where(t => t.Id != missing.Id).ToList();
                CourtDeadlineGroup.KeepComplete(groups, rows);
                Assert.Equal(targets.Where(t => !blocked.Overlaps(t.Keys())), rows);
            }
        }
    }

    [Fact]
    public void CourtInvitationShowsTheSplitEvenWhenTheTotalDoesNotChange()
    {
        var day = DateOnly.FromDateTime(Start.Date);
        var line = new CourtLine(Guid.NewGuid(), 1, Start.ToUniversalTime(), 2, true, Rules.Seats, new());
        var baseline = new TariffSheet(1, []);
        var band = new RateBand(day, day, [5], 16, 17, 2, 200000, 0);
        var updated = new TariffSheet(2, [new ClubRate(Guid.NewGuid(), band)]);
        static (long Rent, long Total) Price(CourtLine line, TariffSheet sheet)
        {
            var row = JsonSerializer.SerializeToElement(line.Show("player", false, false, sheet), JsonSerializerOptions.Web);
            return (row.GetProperty("courtPrice").GetInt64(), row.GetProperty("price").GetInt64());
        }
        Assert.Equal((120000L, 200000L), Price(line, baseline));
        Assert.Equal((200000L, 200000L), Price(line, updated));
        Assert.Equal((120000L, 120000L), Price(line with { Coach = false }, baseline));
        Assert.Equal((120000L, 200000L), Price(line with { Court = 1 }, updated));
    }

    [Fact]
    public void CourtLineMatchesOneReservationAtTheSameInstant()
    {
        var line = new CourtLine(Guid.NewGuid(), 1, Start, 2, true, Rules.Seats, new());
        var utc = Start.ToUniversalTime();
        var own = new Dictionary<(DateTimeOffset, int), bool>
        {
            [(utc, 1)] = true,
            [(utc, 2)] = false,
            [(utc.AddHours(1), 2)] = true,
            [(utc.AddDays(1), 2)] = true
        };
        Assert.False(line.BookedBy(own));
        Assert.True((line with { Coach = false }).BookedBy(own));
        Assert.True((line with { Court = 1 }).BookedBy(own));
        Assert.False((line with { Court = 3, Coach = false }).BookedBy(own));
        Assert.False((line with { Starts = Start.AddHours(-1) }).BookedBy(own));
        own[(utc, 2)] = true;
        Assert.True(line.BookedBy(own));
    }

    [Fact]
    public void CoachSelectionKeepsOriginalPlayCommandFingerprintWhenOmitted()
    {
        var original = new PlayCommand(Guid.NewGuid(), "create", null, null, "2027-01-01", "16:00",
            2, true, Rules, null, null, null, false);
        original.Validate("admin");
        var legacy = new
        {
            original.Key, original.Action, original.Id, original.Revision, original.Date, original.Start,
            original.Court, original.Coach, original.Terms, original.Offer, original.Nominee, original.Fee,
            original.ShortWindow, original.Provider
        };
        Assert.Equal(JsonSerializer.Serialize(legacy), JsonSerializer.Serialize(original));
        var named = original with { CoachId = 6 };
        named.Validate("admin");
        Assert.NotEqual(JsonSerializer.Serialize(original), JsonSerializer.Serialize(named));
        Assert.NotEqual(JsonSerializer.Serialize(named), JsonSerializer.Serialize(named with { CoachId = 5 }));
        Assert.Throws<ClubFailure>(() => named.Validate("player"));
        Assert.Throws<ClubFailure>(() => (named with { Coach = false }).Validate("admin"));
        Assert.Throws<ClubFailure>(() => (named with { CoachId = 0 }).Validate("admin"));
        Assert.Throws<ClubFailure>(() => (named with { CoachId = -1 }).Validate("admin"));
        var join = new PlayCommand(Guid.NewGuid(), "join", Guid.NewGuid(), 1, null, null,
            null, null, null, null, null, Rules.Fee, null);
        join.Validate("player");
        Assert.Throws<ClubFailure>(() => (join with { CoachId = 6 }).Validate("player"));
    }

    [Fact]
    public void OneDueGameDoesNotLockTheOtherNinetyNineRegistrations()
    {
        var batch = new GameDeadlineBatch();
        var first = Guid.NewGuid();
        batch.Include(first, new PlayEvent(Rules, Start) { Phase = "decision" }, true);
        for (int i = 1; i < 100; i++)
            batch.Include(Guid.NewGuid(), new PlayEvent(Rules, Start.AddDays(i)), false);
        Assert.True(batch.Pending);
        Assert.Equal(first, Assert.Single(batch.Ids));
    }

    [Fact]
    public void BatchExpandsOnTheDatabaseBoundaryAndStopsAfterTwoExpansions()
    {
        var ids = Enumerable.Range(0, 7).Select(_ => Guid.NewGuid()).ToArray();
        var batch = new GameDeadlineBatch();
        var cutoff = Start.AddMinutes(-2);
        var later = new PlayEvent(Rules, Start.AddDays(1));
        var withOffer = new PlayEvent(Rules, Start.AddDays(2));
        withOffer.Queue.Offer = new(Guid.NewGuid(), "guest", Start.AddDays(1));
        batch.Include(ids[0], new PlayEvent(Rules, Start) { RegistrationLimit = cutoff }, false);
        batch.Include(ids[1], withOffer, false);
        batch.Include(ids[2], new PlayEvent(Rules, Start) { Phase = "running", DecidedAt = cutoff }, false);
        batch.Include(ids[3], later, false);
        batch.Include(ids[4], new PlayEvent(Rules, Start) { Phase = "cancelled" }, false);
        batch.Include(ids[5], new PlayEvent(Rules, Start.AddHours(1)) { RegistrationLimit = cutoff }, false);
        Assert.False(batch.Pending);
        batch.Include(ids[6], new PlayEvent(Rules, Start.AddHours(2)) { Phase = "decision" }, true);
        Assert.True(batch.HasDeferred);
        Assert.False(batch.Expand(cutoff.AddTicks(-1)));
        Assert.Equal(new[] { ids[1], ids[6] }, batch.Ids);
        Assert.True(batch.Expand(cutoff));
        Assert.Equal(new[] { ids[1], ids[6], ids[0], ids[5] }, batch.Ids);
        Assert.False(batch.Expand(Start.AddTicks(-1)));
        Assert.True(batch.Expand(Start));
        Assert.Equal(ids.Where((_, i) => i != 4).Order(), batch.Ids.Order());
        Assert.False(batch.HasDeferred);
        Assert.False(batch.Expand(later.Starts));
    }

    [Theory]
    [InlineData("open", true)]
    [InlineData("running", true)]
    [InlineData("decision", false)]
    [InlineData("cancelled", false)]
    [InlineData("started", false)]
    public void BoardRechecksRegistrationAndStartWithoutAnInvitation(string phase, bool needsRefresh)
    {
        var game = new PlayEvent(Rules, Start) { Phase = phase };
        var deadline = phase == "open" ? game.Cutoff : Start;
        if (phase == "running")
        {
            game.DecidedAt = game.Cutoff;
            game.Seats.Add(new("player", Guid.NewGuid(), Rules.Fee, "confirmed"));
        }
        game.Evaluate(deadline.AddTicks(-1));
        Assert.Null(game.Queue.Offer);
        Assert.Equal(phase, game.Phase);
        Assert.Equal(needsRefresh, game.HasPendingDeadline);
        game.Evaluate(deadline);
        Assert.Equal(phase switch { "open" => "decision", "running" => "started", _ => phase }, game.Phase);
    }

    [Theory]
    [InlineData(1, "decision")]
    [InlineData(2, "running")]
    [InlineData(3, "running")]
    public void UnderfillUsesOnlyConfirmedSeatsAtTheDeadline(int count, string phase)
    {
        var g = new PlayEvent(Rules, Start);
        for (int i = 0; i < count; i++) g.Seats.Add(new($"player{i}", Guid.NewGuid(), Rules.Fee, "confirmed"));
        g.Seats.Add(new("guest", Guid.NewGuid(), Rules.Fee, "refund_requested"));
        g.Evaluate(g.Cutoff.AddTicks(-1));
        Assert.Equal("open",g.Phase);
        g.Evaluate(g.Cutoff);
        Assert.Equal(phase,g.Phase);
        Assert.Equal(count,g.Count);
        if (count < Rules.Minimum)
        {
            Assert.Throws<ClubFailure>(() => g.Participate("guest","join",null,Rules.Fee,g.Cutoff));
            Assert.Equal(1,g.Count);
            g.Decide(false,g.Cutoff);
            Assert.Equal("cancelled",g.Phase);
            Assert.All(g.Seats,s => Assert.Equal("refund_requested",s.State));
            Assert.Throws<ClubFailure>(() => g.Decide(false,g.Cutoff));
            Assert.Throws<ClubFailure>(() => g.Participate("guest","join",null,Rules.Fee,g.Cutoff));
        }
        else Assert.Throws<ClubFailure>(() => g.Decide(false,g.Cutoff));
    }

    [Theory]
    [InlineData(-1, true)]
    [InlineData(0, false)]
    [InlineData(1, false)]
    public void OnlyAdminCanHoldAnUnderfilledGameStrictlyBeforeStart(int ticks, bool canHold)
    {
        var game = new PlayEvent(Rules, Start);
        var row = new GameRow(Guid.NewGuid(), 3, 1, false, game);
        var now = Start.AddTicks(ticks);
        JsonElement Card(string actor) =>
            JsonSerializer.SerializeToElement(row.Show(actor, [], null, now), JsonSerializerOptions.Web);

        game.Seats.Add(new("player", Guid.NewGuid(), Rules.Fee, "confirmed"));
        game.Queue.Enqueue(Rules.Seats, "guest");
        game.Evaluate(game.Cutoff.AddMinutes(-1));
        var offer = Assert.IsType<Invitation>(game.Queue.Offer);
        Assert.False(Card("admin").GetProperty("canHold").GetBoolean());
        game.Evaluate(game.Cutoff);
        game.Evaluate(now);
        Assert.Equal("decision", game.Phase);
        Assert.Equal(canHold, Card("admin").GetProperty("canHold").GetBoolean());
        Assert.False(Card("player").GetProperty("canHold").GetBoolean());
        Assert.True(Card("player").GetProperty("registered").GetBoolean());
        Assert.False(Card("guest").GetProperty("registered").GetBoolean());
        Assert.Equal(JsonValueKind.Null, Card("guest").GetProperty("offer").ValueKind);
        Assert.Throws<ClubFailure>(() => game.Participate("guest", "accept", offer.Id, Rules.Fee, now));
        Assert.Null(game.DecidedAt);
        Assert.Equal("confirmed", Assert.Single(game.Seats).State);
        if (canHold)
        {
            game.Decide(true, now);
            Assert.Equal("running", game.Phase);
            Assert.Throws<ClubFailure>(() => game.Participate("guest", "accept", offer.Id, Rules.Fee, now));
            Assert.Equal(1, game.Count);
        }
        else
        {
            Assert.Throws<ClubFailure>(() => game.Decide(true, now));
            Assert.Null(game.DecidedAt);
            Assert.Equal(1, game.Count);
            game.Decide(false, now);
            Assert.Equal("cancelled", game.Phase);
            Assert.Equal("refund_requested", Assert.Single(game.Seats).State);
        }
        Assert.False(Card("admin").GetProperty("canHold").GetBoolean());
    }

    [Fact]
    public void AnExplicitDecisionReopensRegistrationAndDoesNotTriggerAnotherUnderfill()
    {
        var g = new PlayEvent(Rules,Start);
        g.Decide(true,g.Cutoff);
        g.Participate("player","join",null,Rules.Fee,g.Cutoff.AddMinutes(1));
        Assert.Equal("running",g.Phase);
        Assert.Equal(1,g.Count);
        Assert.Throws<ClubFailure>(() => g.Participate("guest","join",null,Rules.Fee,Start));
        Assert.Equal("started",g.Phase);
    }

    [Fact]
    public void ManualSelectionAndFifoAreIndependent()
    {
        var first = new WaitingList();
        var second = new WaitingList();
        var manual = new OfferPolicy("manual",30,false);
        var now = Start.AddHours(-2);
        foreach (var actor in new[] { "guest","player" })
        {
            first.Enqueue(Rules.Seats,actor);
            second.Enqueue(manual,actor);
        }
        Assert.Throws<ClubFailure>(() => first.Issue(Rules.Seats,now,Start,"player"));
        Assert.Throws<ClubFailure>(() => second.Issue(manual,now,Start));
        first.Issue(Rules.Seats,now,Start);
        second.Issue(manual,now,Start,"player");
        Assert.Equal("guest",first.Offer!.Actor);
        Assert.Equal("player",second.Offer!.Actor);
        Assert.Equal(now.AddMinutes(15),first.Offer.Until);
        Assert.Equal(now.AddMinutes(30),second.Offer.Until);
        Assert.Throws<ClubFailure>(() => first.Answer("player",first.Offer.Id,now,true));
        Assert.Throws<ClubFailure>(() => first.Answer("guest",first.Offer.Id,first.Offer.Until,true));
        Assert.NotNull(first.Offer);
        first.Expire(first.Offer.Until);
        first.Enqueue(Rules.Seats,"guest");
        Assert.Equal(new[]{"player","guest"}, first.Waiting);
        second.Answer("player",second.Offer.Id,now,false);
        Assert.Throws<ClubFailure>(() => second.Enqueue(manual,"player"));
    }

    [Fact]
    public void AnIncompletePolicyIsNotAProcessingDefault()
    {
        Assert.Throws<ClubFailure>(() => (Rules with { Minimum=4 }).Validate());
        Assert.Throws<ClubFailure>(() => (Rules with { Seats=null! }).Validate());
        Assert.Throws<ClubFailure>(() => new OfferPolicy("fifo",0,true).Validate());
        Assert.Throws<ClubFailure>(() => new OfferPolicy("fifo",15,null).Validate());
        Assert.Throws<ClubFailure>(() => new OfferPolicy("random",15,true).Validate());
    }
}
