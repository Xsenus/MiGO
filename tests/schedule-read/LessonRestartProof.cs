using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Http;
using MiGO.Api.Modules.Booking;
using MiGO.Api.Modules.LocalClub;

namespace MiGO.Schedule.ReadProbe;

// The stand controller keeps the synthetic tab input, never a service instance
// or a cookie for the replacement host. Each pass starts its own Next.js process.
internal static class LessonRestartProof
{
    internal sealed record Handover(string Folder, List<object> Entries)
    {
        internal DirectoryInfo Open()
        {
            const string prefix = "migo-lessons-";
            // Directory.CreateTempSubdirectory uses an 8.3 suffix on Windows
            // and six random letters/digits on Unix. Reject all path components.
            if (!Folder.StartsWith(prefix, StringComparison.Ordinal) || Folder != Path.GetFileName(Folder) ||
                Entries.Count != 2)
                throw new ProofFailure("Unexpected lesson handover.");
            var suffix = Folder[prefix.Length..];
            if (!(OperatingSystem.IsWindows()
                ? suffix.Length == 12 && suffix[8] == '.' && suffix.Remove(8, 1).All(char.IsAsciiLetterOrDigit)
                : suffix.Length == 6 && suffix.All(char.IsAsciiLetterOrDigit)))
                throw new ProofFailure("Unexpected lesson handover.");
            var root = new DirectoryInfo(Path.Combine(Path.GetTempPath(), Folder));
            if (!root.Exists || root.Attributes.HasFlag(FileAttributes.ReparsePoint))
                throw new ProofFailure("Missing temporary lesson volume.");
            return root;
        }
    }

    internal static async Task RunAsync(
        HistoryStaffSessions.Assignment staff,
        Func<HistoryStaffSessions.Assignment, CancellationToken, ValueTask<HistoryStaffSessions.Access>> check,
        Func<ServiceLessonRead> openReader, Func<Guid, string> keyFor, IServiceSelectionLookup lookup,
        Func<HistoryStaffSessions, ServiceLessonRead, ServiceLessonConfirmation, HistoryStaffSessions.Ticket, ServiceLessonRead.Option, CancellationToken, Task> write,
        CancellationToken ct, Func<Handover, Task>? restartChild = null, Handover? previous = null)
    {
        var multiple = restartChild is not null || previous is not null;
        var root = previous?.Open() ?? Directory.CreateTempSubdirectory("migo-lessons-");
        try
        {
            var keys = previous is null ? root.CreateSubdirectory("keys") : new DirectoryInfo(Path.Combine(root.FullName, "keys"));
            if (!keys.Exists || keys.Attributes.HasFlag(FileAttributes.ReparsePoint))
                throw new ProofFailure("Missing private lesson key ring.");
            var tab = previous?.Entries ?? [];
            int requests = 0;
            async Task StartAsync(bool resume)
            {
                var provider = resume ? DataProtectionProvider.Create(keys, policy => policy.DisableAutomaticKeyGeneration())
                    : DataProtectionProvider.Create(keys);
                using var journal = new ServiceLessonJournal(root, provider,
                    staff.Actor, staff.Venue, resume);
                var secret = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32));
                var code = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(12));
                var digest = StaffCodeVerifier.Digest(code);
                var sessions = new HistoryStaffSessions(TimeProvider.System, id => id == digest ? staff : null, check);
                var lessons = openReader();
                ServiceLessonOrder? order = null;
                order = new ServiceLessonOrder(lessons, sessions, staff.Actor, staff.Venue, keyFor, lookup, Send, journal);
                async Task Send(ServiceLessonConfirmation pending, HistoryStaffSessions.Ticket ticket,
                    ServiceLessonRead.Option view, CancellationToken token)
                {
                    if (resume) throw new ProofFailure("Unexpected dispatch after restarting the cabinet.");
                    var partition = order?.Partition(ticket) ?? throw new ProofFailure("Missing storage partition.");
                    await write(sessions, lessons, pending, ticket, view, token);
                    var booking = await ServiceChoiceDocument.FindBookingAsync(lookup, staff.Actor, pending.LookupDocument, token)
                        ?? throw new ProofFailure("Missing original booking.");
                    tab.Add(new { partition = partition.ToString("N"), proof = ticket.Recovery.ToString("N"), booking,
                        claim = new object[] { view.Quote, view.Start, view.End, view.Minutes, view.MinorUnits } });
                }
                await using var app = StandReceiptHost.CreateReceiptProofHost();
                if (multiple)
                    app.Use(async (HttpContext http, RequestDelegate next) =>
                    {
                        var n = Interlocked.Increment(ref requests);
                        try { await next(http); }
                        finally { Console.WriteLine($"D5 local request {n}, HTTP {http.Response.StatusCode}."); }
                    });
                HistoryStaffHost.Map(app, secret, sessions, null, ct, lessons, order);
                await app.StartAsync(ct);
                try
                {
                    var api = StandReceiptHost.ReceiptProofAddress(app).Port;
                    var input = JsonSerializer.Serialize(new { api, key = secret, code, multiple, restart = resume ? tab : null });
                    await ServiceHistoryWebProof.RunWebAsync(input, ct, order: true);
                }
                finally { await app.StopAsync(CancellationToken.None); }
            }

            if (previous is not null)
            {
                await StartAsync(true);
                return;
            }
            await StartAsync(false);
            if (tab.Count != (multiple ? 2 : 1)) throw new ProofFailure("Missing tab selections.");
            var file = Path.Combine(root.FullName, "lessons.bin");
            var before = File.ReadAllBytes(file);
            if (restartChild is null) await StartAsync(true);
            else await restartChild(new(root.Name, tab));
            if (!File.ReadAllBytes(file).AsSpan().SequenceEqual(before))
                throw new ProofFailure("Recovery changed the lesson journal.");
        }
        finally { if (previous is null) root.Delete(true); }
    }
}
