using System.Security.Cryptography;

namespace MiGO.Api.Modules.LocalClub;

// A single disposable API process serves exactly one synthetic venue. No real contacts or messages.
internal sealed class ClubSignIn(TimeProvider clock)
{
    internal const string Header = "X-Club-Session";
    private sealed record Attempt(Guid Id, int Access, string Code, DateTimeOffset Until, int Remaining);
    internal sealed record Ticket(string Actor, int Access, DateTimeOffset Until, Guid Device);
    private readonly Dictionary<string, Attempt> pending = [];
    private readonly Dictionary<string, Ticket> tickets = [];
    private readonly Lock gate = new();

    internal (Guid Id, string Inbox) Start(string actor, int access)
    {
        lock (gate)
        {
            var code = RandomNumberGenerator.GetInt32(1_000_000).ToString("D6", System.Globalization.CultureInfo.InvariantCulture);
            var attempt = new Attempt(Guid.NewGuid(), access, code, clock.GetUtcNow().AddMinutes(2), 5);
            pending[actor] = attempt;
            return (attempt.Id, code);
        }
    }

    internal Ticket Verify(string actor, int access, Guid id, string code)
    {
        lock (gate)
        {
            var now = clock.GetUtcNow();
            if (!pending.TryGetValue(actor, out var item) || item.Id != id || item.Access != access || item.Until <= now)
                throw new ClubFailure("expired");
            pending.Remove(actor);
            if (item.Code != code)
            {
                if (item.Remaining <= 1) throw new ClubFailure("expired");
                pending[actor] = item with { Remaining = item.Remaining - 1 };
                throw new ClubFailure("wrong");
            }
            return new(actor,access,now.AddMinutes(30),Guid.NewGuid());
        }
    }

    // Only successful D2 commits may replace or evict an active local ticket.
    internal string Publish(Ticket ticket, string previous)
    {
        lock (gate)
        {
            var now = clock.GetUtcNow();
            if (ticket.Until <= now) throw new ClubFailure("expired");
            tickets.Remove(previous);
            foreach (var old in tickets.Where(t => t.Value.Until <= now || t.Value.Access != ticket.Access).ToList())
                tickets.Remove(old.Key);
            if (tickets.Count >= 16) tickets.Remove(tickets.MinBy(t => t.Value.Until).Key);
            var token = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
            tickets[token] = ticket;
            return token;
        }
    }

    internal string? Current(string token, int access) => Find(token, access)?.Actor;

    internal Ticket? Find(string token, int access)
    {
        lock (gate)
            return tickets.TryGetValue(token, out var ticket) && ticket.Access == access &&
                ticket.Until > clock.GetUtcNow() ? ticket : null;
    }

    internal void Cancel(string actor, Guid id)
    {
        lock (gate)
            if (pending.TryGetValue(actor, out var item) && item.Id == id) pending.Remove(actor);
    }

    internal void Revoke(string actor)
    {
        lock (gate)
        {
            pending.Remove(actor);
            foreach (var item in tickets.Where(t => t.Value.Actor == actor).ToList()) tickets.Remove(item.Key);
        }
    }

    internal void Logout(string token)
    {
        lock (gate) tickets.Remove(token);
    }
}
