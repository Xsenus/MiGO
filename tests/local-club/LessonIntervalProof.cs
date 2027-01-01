using System.Data;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using MiGO.Api.Modules.LocalClub;
using Npgsql;

// Before the three-site fixture starts changing access policy, the controller seeds
// synthetic claims. Both the interval read and the web calendar use club_runtime.
internal static class LessonIntervalProof
{
    internal static async Task Run(NpgsqlDataSource pool, NpgsqlConnection controller)
    {
        if (Environment.GetEnvironmentVariable("CLUB_INSTALLATION") is not null ||
            Environment.GetEnvironmentVariable("CLUB_MODE") != "demo")
            throw new InvalidOperationException("Expected a disposable calendar fixture.");
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = limit.Token;
        await using var clock = new NpgsqlCommand("SELECT clock_timestamp()", controller);
        var now = new DateTimeOffset((DateTime)(await clock.ExecuteScalarAsync(ct))!);
        var noon = ClubRules.Midnight(now).AddDays(2).AddHours(12);

        await using (var seed = await controller.BeginTransactionAsync(ct))
        {
            await using var roster = new NpgsqlCommand("""
                INSERT INTO club.staff_assignment(tenant,venue,actor,staff_id,display_name)
                SELECT t,v,'coach',person,'Тренер '||person
                FROM (VALUES (1,1),(1,2),(2,1)) sites(t,v) CROSS JOIN (VALUES (41),(42)) trainers(person);
                INSERT INTO club.coach_calendar(tenant,venue,staff_id)
                SELECT tenant,venue,staff_id FROM club.staff_assignment WHERE actor='coach' AND staff_id IN (41,42)
                """, controller);
            await roster.ExecuteNonQueryAsync(ct);
            await using var entries = new NpgsqlCommand("""
                INSERT INTO club.entry(tenant,venue,id,customer,court,coach,coach_id,starts,ends,price,status,payment,version)
                SELECT t,v,gen_random_uuid(),'guest',court,true,person,
                    $1::timestamptz + h * interval '1 hour', $1::timestamptz + (h+1) * interval '1 hour',
                    200000,state,'unpaid',1
                FROM (VALUES (1,1,1,41,0,'confirmed'),(1,1,2,42,1,'confirmed'),(1,1,3,41,1,'cancelled'),
                             (1,2,3,41,1,'confirmed'),(2,1,3,42,0,'confirmed')) e(t,v,court,person,h,state)
                """, controller);
            entries.Parameters.AddWithValue(noon.UtcDateTime);
            await entries.ExecuteNonQueryAsync(ct);
            await using var hold = new NpgsqlCommand("""
                INSERT INTO club.court_line(tenant,venue,id,starts,court,coach,policy,waiting,revision,offer_id,offered_to,expires)
                VALUES(1,1,gen_random_uuid(),$1,1,true,'{"Order":"manual"}','{}',1,gen_random_uuid(),'guest',$2)
                """, controller);
            hold.Parameters.AddWithValue(noon.AddHours(2).UtcDateTime);
            hold.Parameters.AddWithValue(noon.UtcDateTime);
            await hold.ExecuteNonQueryAsync(ct);
            await seed.CommitAsync(ct);
        }

        foreach (var site in new[] { new ClubSite(1,2), new ClubSite(2,1), ClubSite.Home })
        {
            await using var runtime = await pool.OpenConnectionAsync(ct);
            await using var tx = await runtime.BeginTransactionAsync(IsolationLevel.RepeatableRead, ct);
            await using var bind = new NpgsqlCommand("""
                SELECT set_config('club.tenant',$1::int::text,true),set_config('club.venue',$2::int::text,true),
                       set_config('club.actor','player',true)
                """, runtime);
            bind.Parameters.AddWithValue(site.Tenant);
            bind.Parameters.AddWithValue(site.Venue);
            await bind.ExecuteNonQueryAsync(ct);
            await using var access = new NpgsqlCommand("SELECT club.authorize()", runtime);
            if (await access.ExecuteScalarAsync(ct) is not true) throw new InvalidOperationException("Missing player.");
            var calendar = await ClubStore.LoadLessons(runtime, now, true, true, ct);
            void Check(int offset, int minutes, int[] courts, int[] trainers)
            {
                var slot = calendar.Read(noon.AddMinutes(offset).ToUniversalTime(), minutes);
                if (slot.Elapsed || !slot.FreeCourts.SequenceEqual(courts) ||
                    slot.AvailableCoaches is null || !slot.AvailableCoaches.SequenceEqual(trainers) ||
                    slot.WithCoach(3) != (courts.Contains(3) && trainers.Length > 0))
                    throw new InvalidOperationException($"Unexpected lesson at {site} +{offset} for {minutes} minutes.");
            }
            if (site == ClubSite.Home)
            {
                Check(30, 30, [2,3], [42]);
                Check(30, 31, [3], []);
                Check(60, 60, [1,3], [41]);
                Check(90, 31, [3], []);
                Check(120, 60, [2,3], []);
                Check(180, 90, [1,2,3], [41,42]);
            }
            else
            {
                Check(30, 90, [1,2], site.Tenant == 1 ? [42] : [41]);
                Check(120, 60, [1,2,3], [41,42]);
            }
            await tx.CommitAsync(ct);
        }

        await using var services = new ServiceCollection()
            .AddSingleton(new ClubSignIn(TimeProvider.System))
            .AddSingleton(new ClubStaff()).BuildServiceProvider();
        var view = await new ClubStore(pool).Calendar(new DefaultHttpContext { RequestServices = services }, "player", ct);
        var json = JsonSerializer.SerializeToElement(view);
        var slots = json.GetProperty("slots").EnumerateArray().ToArray();
        if (slots.Length != 252 || json.GetProperty("bookings").GetArrayLength() != 0)
            throw new InvalidOperationException("Unexpected player calendar or another customer's booking.");
        foreach (var (hour, busyCourt) in new[] { (0,1), (1,2), (2,1), (3,0) })
        for (int court = 1; court <= 3; court++)
        {
            var slot = slots.Single(s => s.GetProperty("date").GetString() == ClubRules.Date(noon) &&
                s.GetProperty("start").GetString() == ClubRules.Time(noon.AddHours(hour)) &&
                s.GetProperty("court").GetInt32() == court);
            if (slot.GetProperty("available").GetBoolean() != (court != busyCourt) ||
                slot.GetProperty("withCoach").GetBoolean() != (hour == 3) ||
                slot.GetProperty("availableCoaches").ValueKind != JsonValueKind.Null)
                throw new InvalidOperationException("Hourly demo calendar changed.");
        }
        Console.WriteLine("D2 lesson intervals: A1/A2/B, 10 personal windows, 12 hourly courts, holds and guest privacy OK.");
    }
}
