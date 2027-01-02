using System.Security.Cryptography;
using Microsoft.AspNetCore.DataProtection;
using MiGO.Api.Modules.Booking;
using MiGO.Api.Modules.LocalClub;

namespace MiGO.Schedule.ReadProbe;

internal static class LessonJointRecovery
{
    // Only the generated basename of the controller's private temporary directory.
    // No application credentials, booking, tab or stored price cross this boundary.
    internal static DirectoryInfo Folder(string? name)
    {
        const string prefix = "migo-d5-lessons-";
        if (name is null || !name.StartsWith(prefix, StringComparison.Ordinal) ||
            name.Length != prefix.Length + 8 || name[prefix.Length..].Any(c => !char.IsAsciiLetterOrDigit(c) && c != '_'))
            throw new ProofFailure("Invalid lesson storage reference.");
        var root = new DirectoryInfo(Path.Combine(Path.GetTempPath(), name));
        if (!root.Exists || root.Attributes.HasFlag(FileAttributes.ReparsePoint))
            throw new ProofFailure("Missing private lesson storage.");
        return root;
    }

    internal static async Task CheckAsync(DirectoryInfo keys, DirectoryInfo vault, string expected,
        HistoryStaffSessions.Assignment staff,
        Func<HistoryStaffSessions.Assignment, CancellationToken, ValueTask<HistoryStaffSessions.Access>> check,
        IServiceSelectionLookup lookup, IServiceBookingHistory history, int count, CancellationToken ct,
        DirectoryInfo? destination = null, LessonRestoreMismatch? earlier = null, SubmittedServiceChoice? later = null)
    {
        if (!keys.Exists || keys.Attributes.HasFlag(FileAttributes.ReparsePoint))
            throw new ProofFailure("Missing original lesson protection.");
        var provider = DataProtectionProvider.Create(keys, policy => policy.DisableAutomaticKeyGeneration());
        var root = destination is null ? Directory.CreateTempSubdirectory("migo-recovered-lessons-") : null;
        try
        {
            var code = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(12));
            var digest = StaffCodeVerifier.Digest(code);
            var sessions = new HistoryStaffSessions(TimeProvider.System, id => id == digest ? staff : null, check);
            var ticket = await sessions.LoginAsync(code, default, ct);
            try
            {
                var target = destination ?? new DirectoryInfo(Path.Combine(root!.FullName, "recovered"));
                if (earlier is not null)
                    await earlier.RejectAsync(vault, expected, target, provider, sessions, ticket, ct);
                if (later is { } choice)
                    await new LessonRestoreMismatch(lookup, history).RejectLaterAsync(root!, vault, expected, target,
                        provider, sessions, ticket, choice, ct);
                if (await ServiceLessonRecovery.RestoreAsync(vault, expected, target, provider, sessions, ticket,
                    lookup, history, ct) != count)
                    throw new ProofFailure("No consistent lesson snapshot for this schedule.");
                using var journal = new ServiceLessonJournal(new(Path.Combine(target.FullName, "working")),
                    new(Path.Combine(target.FullName, "register")), vault, provider, staff.Actor, staff.Venue, true);
                if (await ServiceLessonRecovery.VerifyAsync(journal, sessions, ticket, lookup, history, ct) != count ||
                    journal.BackupId() != expected)
                    throw new ProofFailure("Restored lesson and history do not agree.");
            }
            finally { sessions.Logout(ticket.Handle, ticket.View); }
        }
        finally { root?.Delete(true); }
    }

    internal static async Task ReadAsync(HistoryStaffSessions.Assignment staff, PostgresBookingConfirm lookup,
        PostgresServiceBookingHistory history, SubmittedServiceChoice later, CancellationToken ct)
    {
        // The controller releases this reference only after it has verified all
        // independently reconstructed receipts, choices, directory and timings.
        Console.Out.Flush();
        var reference = await Console.In.ReadLineAsync(ct);
        if (reference is not { Length: <= 120 } || reference.Split(' ') is not [var name, var marker] ||
            marker.Length != 66 || !marker.StartsWith("01", StringComparison.Ordinal) ||
            !marker.All(char.IsAsciiHexDigit) || await Console.In.ReadLineAsync(ct) is not null)
            throw new ProofFailure("Invalid lesson restore reference.");
        var root = Folder(name);
        await CheckAsync(new(Path.Combine(root.FullName, "keys")), new(Path.Combine(root.FullName, "vault")),
            marker, staff, history.CheckStaffAsync, lookup, history, 1, ct, later: later);
        Console.WriteLine("D5 restored lessons: independent results checked first, protected journal and fresh D2 access, later journal refused after one match, same path retried, receipt matched by court time and ID at 1800, read only.");
    }
}
