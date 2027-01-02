using System.Text.Json.Serialization;

namespace MiGO.Api.Modules.LocalClub;

// A queue belongs to exactly one aggregate. Policy is an immutable snapshot for this queue.
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
internal sealed record OfferPolicy(string Order, int Minutes, bool? Rejoin)
{
    internal void Validate()
    {
        if (Order is not ("fifo" or "manual") || Minutes is < 1 or > 1440 || Rejoin is null)
            throw new ClubFailure("invalid");
    }
}

internal sealed record Invitation(Guid Id, string Actor, DateTimeOffset Until);

internal sealed class WaitingList
{
    public List<string> Waiting { get; init; } = [];
    public HashSet<string> Closed { get; init; } = [];
    public Invitation? Offer { get; set; }

    internal void Enqueue(OfferPolicy policy, string actor)
    {
        policy.Validate();
        if (Waiting.Contains(actor) || Offer?.Actor == actor || (policy.Rejoin != true && Closed.Contains(actor)))
            throw new ClubFailure("stale");
        Waiting.Add(actor);
    }

    internal void Withdraw(string actor)
    {
        if (!Waiting.Remove(actor)) throw new ClubFailure("stale");
        Closed.Add(actor);
    }

    internal void Issue(OfferPolicy policy, DateTimeOffset now, DateTimeOffset cutoff, string? nominee = null)
    {
        policy.Validate();
        if (Offer is not null || Waiting.Count == 0 || now >= cutoff) throw new ClubFailure("stale");
        if ((policy.Order == "manual") != (nominee is not null)) throw new ClubFailure("denied");
        string actor = nominee ?? Waiting[0];
        if (!Waiting.Remove(actor)) throw new ClubFailure("stale");
        var expiry = now.AddMinutes(policy.Minutes);
        Offer = new(Guid.NewGuid(), actor, expiry < cutoff ? expiry : cutoff);
    }

    internal void Answer(string actor, Guid? id, DateTimeOffset now, bool accept)
    {
        if (Offer is null || Offer.Actor != actor || Offer.Id != id || now >= Offer.Until)
            throw new ClubFailure("stale");
        if (!accept) Closed.Add(actor);
        Offer = null;
    }

    internal void Expire(DateTimeOffset now)
    {
        if (Offer is not { } current || now < current.Until) return;
        Closed.Add(current.Actor);
        Offer = null;
    }

    internal void Stop()
    {
        Offer = null;
        Waiting.Clear();
    }
}

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
internal sealed record PlayTerms(int Minimum, int Capacity, long Fee, int CutoffMinutes, OfferPolicy Seats)
{
    internal void Validate()
    {
        if (Capacity is < 1 or > 100 || Minimum < 1 || Minimum > Capacity ||
            Fee is < 0 or > 100000000 || CutoffMinutes is < 1 or > 10080 || Seats is null)
            throw new ClubFailure("invalid");
        Seats.Validate();
    }
}

internal sealed record Seat(string Actor, Guid Id, long Amount, string State);

internal sealed class PlayEvent(PlayTerms terms, DateTimeOffset starts)
{
    public PlayTerms Terms { get; init; } = terms;
    public DateTimeOffset Starts { get; init; } = starts;
    public List<Seat> Seats { get; init; } = [];
    public WaitingList Queue { get; init; } = new();
    public string Phase { get; set; } = "open";
    public DateTimeOffset? RegistrationLimit { get; init; }
    public DateTimeOffset? DecidedAt { get; set; }
    [JsonIgnore] public DateTimeOffset Cutoff => RegistrationLimit ?? Starts.AddMinutes(-Terms.CutoffMinutes);
    [JsonIgnore] public int Count => Seats.Count(s => s.State == "confirmed");
    [JsonIgnore] public bool Available => Count < Terms.Capacity;
    internal bool HasPendingDeadline => Phase is "open" or "running" || Queue.Offer is not null;

    // Evaluate on every read and before every action, including after a worker outage.
    // The test clock is supplied by the database. A client cannot move the deadline.
    internal void Evaluate(DateTimeOffset now)
    {
        Terms.Validate();
        if (Phase is "cancelled" or "decision" or "started") return;
        if (now >= Cutoff && DecidedAt is null)
        {
            Phase = Count < Terms.Minimum ? "decision" : "running";
        }
        if (now >= Starts && Phase != "decision") Phase = "started";
        if (Phase is "decision" or "started") { Queue.Stop(); return; }
        Queue.Expire(now);
        if (Terms.Seats.Order == "fifo" && Available && Queue.Waiting.Count > 0 && Queue.Offer is null)
            Queue.Issue(Terms.Seats, now, Phase == "open" ? Cutoff : Starts);
    }

    internal bool CanHold(DateTimeOffset now) => Phase == "decision" && now < Starts;

    internal void Decide(bool holdGame, DateTimeOffset now)
    {
        Evaluate(now);
        if (holdGame ? !CanHold(now) : Phase != "decision") throw new ClubFailure("stale");
        Phase = holdGame ? "running" : "cancelled";
        DecidedAt = now;
        if (holdGame) return;
        for (int i = 0; i < Seats.Count; i++)
            if (Seats[i].State == "confirmed") Release(i);
    }

    private void Release(int index)
    {
        var seat = Seats[index];
        Seats[index] = seat with { State = seat.Amount > 0 ? "refund_requested" : "cancelled" };
    }

    internal void Participate(string actor, string action, Guid? offer, long? price, DateTimeOffset now)
    {
        if (actor is not ("player" or "guest")) throw new ClubFailure("denied");
        // A late answer must not advance the queue. Expiry is a separate transition.
        if (action is "accept" or "decline" && (Queue.Offer is not { } current ||
            current.Actor != actor || current.Id != offer || now >= current.Until)) throw new ClubFailure("stale");
        Evaluate(now);
        if (Phase is not ("open" or "running")) throw new ClubFailure("stale");
        int existing = Seats.FindIndex(s => s.Actor == actor && s.State == "confirmed");
        if (action == "leave")
        {
            if (existing < 0) throw new ClubFailure("stale");
            Release(existing);
        }
        else
        {
            if (existing >= 0) throw new ClubFailure("stale");
            switch (action)
            {
                case "join":
                case "accept":
                    if (price != Terms.Fee || !Available) throw new ClubFailure("stale");
                    if (action == "accept") Queue.Answer(actor, offer, now, true);
                    else if (Queue.Waiting.Count > 0 || Queue.Offer is not null) throw new ClubFailure("busy");
                    Seats.Add(new(actor, Guid.NewGuid(), Terms.Fee, "confirmed"));
                    break;
                case "wait":
                    if (Available && Queue.Offer is null && Queue.Waiting.Count == 0) throw new ClubFailure("stale");
                    Queue.Enqueue(Terms.Seats, actor);
                    break;
                case "withdraw": Queue.Withdraw(actor); break;
                case "decline": Queue.Answer(actor, offer, now, false); break;
                default: throw new ClubFailure("invalid");
            }
        }
        Evaluate(now);
    }
}
