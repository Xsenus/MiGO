using System.Text.Json;
using System.Text.Json.Serialization;
using MiGO.Api.Modules.Pricing;
using MiGO.Api.Modules.Schedule;

namespace MiGO.Schedule.ReadProbe;

// Only the synthetic publisher and the offline reader share this envelope. It is never passed
// to the restored PostgreSQL client or emitted in the stand log.
internal static class TariffArchiveProof
{
    internal sealed record Transfer(TariffArchive Active, TariffArchive Stopped, TariffArchive Neighbor);
    private sealed record Initial(TariffArchive Active, TariffArchive Neighbor);
    private static Guid Id(int family, int number) => Guid.Parse($"{family}0000000-0000-0000-0000-{number:D12}");

    private static readonly JsonSerializerOptions Settings = new()
    {
        AllowDuplicateProperties = false,
        RespectRequiredConstructorParameters = true,
        RespectNullableAnnotations = true,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        MaxDepth = 5
    };

    internal static void Send(Transfer snapshots) =>
        Console.WriteLine("D5 tariff transfer: " + Convert.ToBase64String(JsonSerializer.SerializeToUtf8Bytes(snapshots, Settings)));

    internal static int Read()
    {
        // No connection, credentials, IDs of bookings, offers or sessions. Bound the entire pipe.
        var buffer = new char[32769];
        int length = Console.In.ReadBlock(buffer, 0, buffer.Length);
        if (length == 0 || length == buffer.Length) return 1;
        try
        {
            var text = new string(buffer, 0, length);
            var bytes = Convert.FromBase64String(text);
            if (Convert.ToBase64String(bytes) != text ||
                JsonSerializer.Deserialize<Transfer>(bytes, Settings) is not { } archives ||
                !bytes.AsSpan().SequenceEqual(JsonSerializer.SerializeToUtf8Bytes(archives, Settings)) ||
                !Verify(archives))
                return 1;
        }
        catch (Exception ex) when (ex is JsonException or FormatException) { return 1; }
        Console.WriteLine("D5 offline tariffs: A 1100/1300/1400 then paused, B 1800, old IDs denied, reader only.");
        return 0;
    }

    // The test controller waits for both readers to withhold A before sending either body.
    // These fixed replies contain no plan material or identifiers.
    internal static int Follow()
    {
        static byte[] Frame()
        {
            var buffer = new char[32768];
            int n = 0;
            while (true)
            {
                var c = Console.In.Read();
                if (c == '\n') break;
                if (c < 0 || n >= buffer.Length) throw new FormatException();
                buffer[n++] = (char)c;
            }
            var raw = new string(buffer, 0, n);
            var value = Convert.FromBase64String(raw);
            if (n == 0 || Convert.ToBase64String(value) != raw) throw new FormatException();
            return value;
        }

        try
        {
            var a = new TariffScope(Id(1,1), Id(2,1), Id(4,24));
            var b = a with { TenantId = Id(1,2) };
            var replica = TariffSource.Replica.Create([a,b])!;
            var start = new DateTimeOffset(2044, 1, 15, 8, 5, 0, TimeSpan.Zero);
            long? Price(TariffScope scope) => TariffCalculator.Calculate(scope, replica.Reader.Read(scope)?.Active,
                new(start, start.AddMinutes(45))).Amount?.MinorUnits;
            if (JsonSerializer.Deserialize<Initial>(Frame(), Settings) is not { } pair ||
                !replica.Announce(a, pair.Active.Manifest) || !replica.Install(a, pair.Active.Contents) ||
                !replica.Announce(b, pair.Neighbor.Manifest) || !replica.Install(b, pair.Neighbor.Contents) ||
                replica.Reader.Read(a) is not { Revision: 3, Active: { } old } || Price(a) != 1400 || Price(b) != 1800 ||
                replica.Reader.CanOpenBooking || replica.Reader.MatchesOffer(old) || replica.Reader.TryPin(old) is not null)
                return 1;
            Console.WriteLine("active");
            if (JsonSerializer.Deserialize<TariffManifest>(Frame(), Settings) is not { Revision: 4, Version: null } notice ||
                !replica.Announce(a, notice) || replica.Reader.Read(a) is not null ||
                replica.Reader.TryPin(old) is not null || replica.Install(a, pair.Active.Contents) ||
                replica.Announce(a, pair.Active.Manifest) || Price(a) is not null || Price(b) != 1800)
                return 1;
            Console.WriteLine("withheld");
            if (!replica.Install(a, Frame()) || replica.Reader.Read(a) is not { Revision: 4, Active: null } ||
                replica.Announce(a, pair.Active.Manifest) || Price(a) is not null || Price(b) != 1800)
                return 1;
            Console.WriteLine("paused");
            return Console.In.Read() == -1 ? 0 : 1;
        }
        catch (Exception ex) when (ex is JsonException or FormatException) { return 1; }
    }

    private static bool Verify(Transfer snapshots)
    {
        var a = new TariffScope(Id(1,1), Id(2,1), Id(4,24));
        var b = a with { TenantId = Id(1,2) };
        var start = new DateTimeOffset(2044, 1, 15, 8, 5, 0, TimeSpan.Zero);
        var game = new ScheduleWindow(start, start.AddMinutes(45));
        static TariffHistory? Open(TariffScope scope, TariffArchive data) =>
            TariffArchive.Restore(scope, data.Manifest, data.Contents);

        if (Open(a, snapshots.Active) is not { Publications.Count: 3 } active ||
            Open(a, snapshots.Stopped) is not { Publications.Count: 4 } stopped ||
            Open(b, snapshots.Neighbor) is not { Publications.Count: 1 } neighbor ||
            Open(a, snapshots.Neighbor) is not null || Open(b, snapshots.Active) is not null ||
            TariffArchive.Restore(a, snapshots.Stopped.Manifest, snapshots.Active.Contents) is not null ||
            active.Reader.Read(b) is not null || neighbor.Reader.Read(a) is not null ||
            active.Publications[0].Active?.Id != Id(4,25) || neighbor.Publications[0].Active?.Id != Id(4,25) ||
            stopped.Reader.Read(a) is not { Revision: 4, Active: null } pause ||
            active.Reader.TryPublish(a, 3, null) || stopped.Reader.TryPublish(a, 4, active.Publications[2].Active))
            return false;

        bool Price(TariffPublication publication, long total, params (int End, long Rate)[] parts)
        {
            if (TariffCalculator.Calculate(publication.Scope, publication.Active, game).Amount is not { Currency: "XXX" } price ||
                price.MinorUnits != total || price.Slices.Count != parts.Length) return false;
            var from = game.Start;
            for (int i = 0; i < parts.Length; ++i)
            {
                var until = game.Start.AddMinutes(parts[i].End);
                if (price.Slices[i] != new HourlyRate(new(from, until), parts[i].Rate)) return false;
                from = until;
            }
            return from == game.End;
        }

        for (int i = 0; i < active.Publications.Count; ++i)
        {
            var before = active.Publications[i];
            if (before.Encode() != stopped.Publications[i].Encode() ||
                stopped.Reader.TrySynchronize(TariffPublication.Create(a, 5, before.Active)!))
                return false;
        }
        return Price(active.Publications[0], 1100, (25,1200), (45,1800)) &&
            Price(active.Publications[1], 1300, (10,1200), (30,1950), (45,1800)) &&
            Price(active.Reader.Read(a)!, 1400, (5,1200), (10,0), (30,1950), (35,1800), (45,3000)) &&
            active.Reader.TrySynchronize(pause) && active.Reader.Read(a)!.Active is null &&
            Price(neighbor.Reader.Read(b)!, 1800, (45,2400));
    }
}
