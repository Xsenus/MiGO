using System.Diagnostics;
using MiGO.Api.Modules.Booking;

namespace MiGO.Schedule.ReadProbe;

// Exercise the actual publication boundary independently of D4. Fixed bytes stand
// in for the sealed documents. No credentials, ports or paths are sent to the child.
internal static class LessonInterruptionProof
{
    private const string Prefix = "migo-lesson-interrupt-";
    private enum Stop { Staged, Accepted, BackedUp }

    internal static int Write()
    {
        var root = new DirectoryInfo(Directory.GetCurrentDirectory());
        if (!root.Name.StartsWith(Prefix, StringComparison.Ordinal) ||
            root.Attributes.HasFlag(FileAttributes.ReparsePoint) || root.EnumerateFileSystemInfos().Any())
            return 2;
        using var store = new ServiceLessonStorage(root.CreateSubdirectory("working"),
            root.CreateSubdirectory("register"), resume: false);
        using var backup = new ServiceLessonBackup(root.CreateSubdirectory("vault"), resume: false);
        store.Stage(0, [0]);
        store.Accept();
        backup.Publish([0], store.Accepted, []);
        var empty = store.Accepted;
        store.Stage(1, [1, 21]);
        store.Accept();
        backup.Publish([1, 21], store.Accepted, empty);
        var prior = store.Accepted;
        store.Stage(2, [2, 42]);
        Console.WriteLine("D5_STAGED");
        Console.Out.Flush();
        if (Console.ReadLine() != "accept") return 3;
        store.Accept();
        Console.WriteLine("D5_ACCEPTED");
        Console.Out.Flush();
        if (Console.ReadLine() != "backup") return 4;
        backup.Publish([2, 42], store.Accepted, prior);
        Console.WriteLine("D5_BACKED_UP");
        Console.Out.Flush();
        // Wait for the controller to stop this process without managed disposal.
        Console.ReadLine();
        return 5;
    }

    internal static async Task CheckAsync(CancellationToken ct)
    {
        await InterruptAsync(Stop.Staged, ct);
        await InterruptAsync(Stop.Accepted, ct);
        await InterruptAsync(Stop.BackedUp, ct);
    }

    private static async Task InterruptAsync(Stop stop, CancellationToken ct)
    {
        var root = Directory.CreateTempSubdirectory(Prefix);
        try
        {
            var start = new ProcessStartInfo("dotnet")
            {
                WorkingDirectory = root.FullName, UseShellExecute = false, CreateNoWindow = true,
                RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true
            };
            start.ArgumentList.Add(typeof(LessonInterruptionProof).Assembly.Location);
            start.ArgumentList.Add("--stage-lesson-fixture");
            start.Environment.Clear();
            foreach (var key in new[] { "PATH", "SystemRoot", "TEMP", "TMP", "TMPDIR" })
                if (Environment.GetEnvironmentVariable(key) is { } value) start.Environment[key] = value;
            using var child = Process.Start(start) ?? throw new ProofFailure("No isolated lesson writer.");
            var errors = child.StandardError.BaseStream.CopyToAsync(Stream.Null);
            try
            {
                if (await child.StandardOutput.ReadLineAsync(ct) != "D5_STAGED")
                    throw new ProofFailure("Lesson writer stopped before staging.");
                if (stop != Stop.Staged)
                {
                    await child.StandardInput.WriteLineAsync("accept".AsMemory(), ct);
                    if (await child.StandardOutput.ReadLineAsync(ct) != "D5_ACCEPTED")
                        throw new ProofFailure("Lesson writer stopped before accepting.");
                }
                if (stop == Stop.BackedUp)
                {
                    await child.StandardInput.WriteLineAsync("backup".AsMemory(), ct);
                    if (await child.StandardOutput.ReadLineAsync(ct) != "D5_BACKED_UP")
                        throw new ProofFailure("Lesson writer stopped before backup.");
                }
                if (child.HasExited) throw new ProofFailure("Expected a live lesson writer.");
                child.Kill();
                await child.WaitForExitAsync(ct);
                await errors;
            }
            finally
            {
                if (!child.HasExited)
                {
                    child.Kill();
                    await child.WaitForExitAsync();
                }
            }

            var working = new DirectoryInfo(Path.Combine(root.FullName, "working"));
            var register = new DirectoryInfo(Path.Combine(root.FullName, "register"));
            using var reopened = new ServiceLessonStorage(working, register, resume: true);
            using var backup = new ServiceLessonBackup(new DirectoryInfo(Path.Combine(root.FullName, "vault")), true);
            var (revision, bytes) = reopened.Open();
            var accept = stop != Stop.Staged;
            if (revision != (accept ? 2 : 1) ||
                !bytes.AsSpan().SequenceEqual(accept ? new byte[] { 2, 42 } : new byte[] { 1, 21 }))
                throw new ProofFailure("Unexpected lesson checkpoint after process interruption.");
            if (stop == Stop.Accepted)
            {
                backup.RequireCurrent(ServiceLessonStorage.Checkpoint(1, [1, 21]));
                try { backup.RequireCurrent(reopened.Accepted); }
                catch (InvalidDataException) { return; }
                throw new ProofFailure("Accepted an incomplete lesson backup.");
            }
            backup.RequireCurrent(reopened.Accepted);
            var prior = reopened.Accepted.ToArray();
            // Reuse of the abandoned slot is safe only after selecting the accepted version.
            reopened.Stage(revision + 1, [3, 63]);
            reopened.Accept();
            backup.Publish([3, 63], reopened.Accepted, prior);
        }
        finally { root.Delete(true); }
    }
}
