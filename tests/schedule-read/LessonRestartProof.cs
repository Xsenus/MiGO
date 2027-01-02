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
        Func<ServiceLessonRead> openReader, Func<Guid, string> keyFor, IServiceSelectionLookup lookup, IServiceBookingHistory history,
        Func<HistoryStaffSessions, ServiceLessonRead, ServiceLessonConfirmation, HistoryStaffSessions.Ticket, ServiceLessonRead.Option, CancellationToken, Task> write,
        CancellationToken ct, Func<Handover, Task>? restartChild = null, Handover? previous = null,
        LessonRestoreMismatch? earlierSchedule = null)
    {
        var multiple = restartChild is not null || previous is not null;
        var root = previous?.Open() ?? Directory.CreateTempSubdirectory("migo-lessons-");
        try
        {
            DirectoryInfo Volume(string name) => previous is null
                ? root.CreateSubdirectory(name) : new DirectoryInfo(Path.Combine(root.FullName, name));
            var backup = multiple ? root :
                LessonJointRecovery.Folder(Environment.GetEnvironmentVariable("MIGO_D5_LESSON_VAULT"));
            if (!multiple && backup.EnumerateFileSystemInfos().Any())
                throw new ProofFailure("Expected unused temporary lesson storage.");
            var keys = multiple ? Volume("keys") : backup.CreateSubdirectory("keys");
            var restored = new DirectoryInfo(Path.Combine(root.FullName, "restored"));
            if (previous is not null && (!restored.Exists || restored.Attributes.HasFlag(FileAttributes.ReparsePoint)))
                throw new ProofFailure("Missing restored lesson directory.");
            var newWorking = new DirectoryInfo(Path.Combine(restored.FullName, "working"));
            var newRegister = new DirectoryInfo(Path.Combine(restored.FullName, "register"));
            var working = previous is null ? Volume("working") : newWorking;
            var register = previous is null ? Volume("register") : newRegister;
            var vault = multiple ? Volume("vault") : backup.CreateSubdirectory("vault");
            string? expected = null;
            if (!keys.Exists || keys.Attributes.HasFlag(FileAttributes.ReparsePoint))
                throw new ProofFailure("Missing private lesson key ring.");
            var tab = previous?.Entries ?? [];
            int requests = 0;
            async Task StartAsync(bool resume)
            {
                var provider = resume ? DataProtectionProvider.Create(keys, policy => policy.DisableAutomaticKeyGeneration())
                    : DataProtectionProvider.Create(keys);
                using var journal = new ServiceLessonJournal(working, register, vault, provider,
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
                    if (!resume) expected = journal.BackupId();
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
            await LessonInterruptionProof.CheckAsync(ct);
            var even = Path.Combine(working.FullName, "lessons.bin");
            var odd = Path.Combine(working.FullName, "lessons.alt.bin");
            var marker = Path.Combine(register.FullName, "accepted.bin");
            var active = multiple ? even : odd;
            var prior = multiple ? odd : even;
            var latest = Path.Combine(vault.FullName, "latest.bin");
            var before = new[] { even, odd, marker, latest }.ToDictionary(path => path, File.ReadAllBytes);
            if (before[marker][0] != tab.Count || expected is null || expected != Convert.ToHexString(before[marker]) ||
                !before[latest].AsSpan().SequenceEqual(before[active])) throw new ProofFailure("Unexpected lesson checkpoint.");
            var reader = DataProtectionProvider.Create(keys, policy => policy.DisableAutomaticKeyGeneration());
            // Return the previous valid protected payload without changing the trusted register.
            File.WriteAllBytes(active, before[prior]);
            try
            {
                using var stale = new ServiceLessonJournal(working, register, vault, reader, staff.Actor, staff.Venue, true);
                throw new ProofFailure("Reopened a stale lesson publication.");
            }
            catch (InvalidDataException)
            {
                if (!File.ReadAllBytes(active).AsSpan().SequenceEqual(before[prior]))
                    throw new ProofFailure("Stale lesson was silently overwritten.");
            }
            finally { File.WriteAllBytes(active, before[active]); }
            // Return a complete earlier pair. The sealed backup must detect it
            // even though the earlier slot still matches this prior register.
            var earlier = ServiceLessonStorage.Checkpoint(tab.Count - 1, before[prior]);
            File.WriteAllBytes(marker, earlier);
            try
            {
                try
                {
                    using var stale = new ServiceLessonJournal(working, register, vault, reader, staff.Actor, staff.Venue, true);
                    throw new ProofFailure("Reopened a jointly rolled back lesson journal.");
                }
                catch (InvalidDataException) { }
                if (multiple && earlierSchedule is null) throw new ProofFailure("Missing earlier schedule.");
                await LessonJointRecovery.CheckAsync(keys, vault, expected, staff, check, lookup, history, tab.Count, ct,
                    restored, earlierSchedule);
                if (!File.ReadAllBytes(marker).AsSpan().SequenceEqual(earlier))
                    throw new ProofFailure("Restore rewrote the original register.");
            }
            finally { File.WriteAllBytes(marker, before[marker]); }
            working = newWorking;
            register = newRegister;
            before.Add(Path.Combine(working.FullName, Path.GetFileName(active)), before[active]);
            before.Add(Path.Combine(register.FullName, "accepted.bin"), before[marker]);
            if (restartChild is null) await StartAsync(true);
            else await restartChild(new(root.Name, tab));
            if (before.Any(pair => !File.ReadAllBytes(pair.Key).AsSpan().SequenceEqual(pair.Value)))
                throw new ProofFailure("Recovery changed the lesson journal.");
            if (multiple)
            {
                await LessonJointRecovery.CheckAsync(keys, vault, expected, staff, check, lookup, history, tab.Count, ct);
            }
            else Console.WriteLine("D5 lesson backup: " + expected);
        }
        finally { if (previous is null) root.Delete(true); }
    }
}
