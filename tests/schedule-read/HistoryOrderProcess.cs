using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using MiGO.Api.Modules.Access;
using MiGO.Api.Modules.Booking;

namespace MiGO.Schedule.ReadProbe;

// The synthetic publisher creates its own volume directory. Its two input bytes
// determine WHEN to publish, never the path, club, configuration or revision.
internal static class HistoryOrderProcess
{
    private static readonly Guid A = Guid.Parse("10000000-0000-0000-0000-000000000001");
    private static readonly Guid B = Guid.Parse("10000000-0000-0000-0000-000000000002");

    private sealed class NoDatabase : IServiceHistoryAccess
    {
        public ValueTask<Guid[]?> AllowedAsync(VerifiedVenueCalendarContext actor,
            HistoryVenue[] candidates, CancellationToken ct) => throw new InvalidOperationException();
        public ValueTask<ServiceHistoryLookup> LookupAsync(VerifiedVenueCalendarContext actor,
            ServiceHistoryQuery query, CancellationToken ct) => throw new InvalidOperationException();
    }

    // Operator-only commands for trusted stand files. No database or network
    // settings are needed. Do not output paths, catalog entries or receipts.
    internal static async Task<int> WatchAsync(string[] args, TextWriter output)
    {
        var cycles = 0;
        if (args.Length is not (7 or 8) ||
            !int.TryParse(args[6], NumberStyles.None, CultureInfo.InvariantCulture, out var seconds) ||
            seconds is < 1 or > 86400 ||
            args.Length == 8 && (!int.TryParse(args[7], NumberStyles.None, CultureInfo.InvariantCulture, out cycles)
                || cycles < 1))
        {
            output.WriteLine("Expected --history-orders watch <catalog> <orders> <vault> <register> <seconds> [cycles]");
            return 2;
        }
        using var stop = new CancellationTokenSource();
        void Cancel(object? sender, ConsoleCancelEventArgs e)
        {
            e.Cancel = true;
            stop.Cancel();
        }
        Console.CancelKeyPress += Cancel;
        try
        {
            // Read the catalog afresh for every scan, never overlap scans or
            // silently enroll a lost register. The first refusal stops the loop.
            string[] sync = [args[0], "sync", .. args[2..6]];
            while (!stop.IsCancellationRequested)
            {
                var result = Offline(sync, output);
                if (result != 0 || cycles > 0 && --cycles == 0) return result;
                await Task.Delay(TimeSpan.FromSeconds(seconds), stop.Token);
            }
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
        finally { Console.CancelKeyPress -= Cancel; }
        return 0;
    }

    internal static int Offline(string[] args, TextWriter output)
    {
        if (args is not (["--history-orders", "save" or "verify", _, _, _] or
                         ["--history-orders", "restore" or "enroll" or "sync" or "current" or "recover", _, _, _, _]) ||
            args.Any(string.IsNullOrWhiteSpace))
        {
            output.WriteLine("Expected --history-orders save <catalog> <orders> <backup> | verify <catalog> <orders> <digest> | restore <catalog> <new-directory> <backup> <digest> | enroll/sync/current/recover <catalog> <orders> <vault> <register>");
            return 2;
        }
        try
        {
            using var seed = File.OpenRead(args[2]);
            var target = new DirectoryInfo(args[3]);
            var directory = ServiceHistoryCatalog.Load(new NoDatabase(), seed,
                args[1] is "restore" or "recover" ? null : target);
            if (args[1] is "enroll" or "sync" or "current" or "recover")
            {
                var journal = new HistoryOrderJournal(new DirectoryInfo(args[4]), new DirectoryInfo(args[5]));
                var ok = args[1] switch
                {
                    "enroll" => journal.Run(directory, HistoryOrderJournal.Action.Enroll),
                    "sync" => journal.Run(directory, HistoryOrderJournal.Action.Sync),
                    "current" => journal.Run(directory, HistoryOrderJournal.Action.Check),
                    "recover" => journal.Recover(directory, target),
                    _ => false
                };
                if (ok)
                {
                    output.WriteLine("D5 order " + args[1] + " OK.");
                    return 0;
                }
            }
            if (args[1] == "save" && directory.BackupOrders(new FileInfo(args[4])) is { } saved)
            {
                output.WriteLine(saved);
                return 0;
            }
            if (args[1] == "verify" && directory.MatchesOrderBackup(args[4]))
            {
                output.WriteLine("D5 orders match.");
                return 0;
            }
            if (args[1] == "restore" && directory.RestoreOrders(new FileInfo(args[4]), args[5], target))
            {
                output.WriteLine("D5 orders restored.");
                return 0;
            }
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException
            or ArgumentException or NotSupportedException)
        {
            // Same generic failure for unavailable files, an invalid catalog or a mismatched copy.
        }
        output.WriteLine("D5 order operation failed.");
        return 1;
    }

    internal static int Publish()
    {
        if (!Console.IsInputRedirected || !Console.IsOutputRedirected) return 2;
        var root = Directory.CreateTempSubdirectory("migo-d5-order-");
        try
        {
            var editor = ServiceHistoryCatalogProof.Open(new NoDatabase(), root);
            if (!editor.InitializeOrder(A) || !editor.InitializeOrder(B)) return 1;
            // Hold the real interprocess lease across the reader's first list.
            // The peer must be able to read, but its own publication must fail.
            using (File.Open(Path.Combine(root.FullName, $"{A:N}.courts.json.lock"),
                FileMode.Open, FileAccess.Write, FileShare.None))
            {
                Console.WriteLine(root.Name);
                if (Console.Read() != '3') return 1;
            }
            ServiceHistoryCatalogProof.Reorder(editor, A);
            using var seed = JsonDocument.Parse(File.ReadAllBytes("infra/stand/d5-history-directory.json"));
            var venues = seed.RootElement.GetProperty("venues").EnumerateArray()
                .Where(site => site.GetProperty("tenant").GetGuid() == A).ToArray();
            using var first = new MemoryStream(JsonSerializer.SerializeToUtf8Bytes(new { version = 1, venues }));
            if (!editor.TryReload(A, 2, first) || editor.Revision(A) != 3) return 1;
            Console.WriteLine("3");
            if (Console.Read() != '4') return 1;
            ServiceHistoryCatalogProof.Reorder(editor, A, 3);
            Console.WriteLine("4");
            return Console.Read() == -1 ? 0 : 1;
        }
        finally
        {
            RemoveFixture(root);
        }
    }

    private static void RemoveFixture(DirectoryInfo root)
    {
        foreach (var tenant in new[] { A, B })
        {
            var file = Path.Combine(root.FullName, $"{tenant:N}.courts.json");
            File.Delete(file);
            File.Delete(file + ".alternate");
            File.Delete(file + ".current");
            File.Delete(file + ".lock");
        }
        root.Delete();
    }

    // The parent owns this separate temporary directory. Only its generated leaf
    // name crosses the boundary. Never derive paths from the order document.
    internal static FileInfo BackupFile()
    {
        const string prefix = "migo-d5-orders-";
        var name = Environment.GetEnvironmentVariable("MIGO_D5_ORDER_VAULT");
        if (name is null || !name.StartsWith(prefix, StringComparison.Ordinal) ||
            name.Length <= prefix.Length || name.Length > 64 ||
            name[prefix.Length..].Any(c => !char.IsAsciiLetterOrDigit(c) && c != '_'))
            throw new ProofFailure("Missing temporary D5 order vault.");
        return new FileInfo(Path.Combine(Path.GetTempPath(), name, "orders.json"));
    }

    internal static async Task RecoverAsync(IServiceHistoryAccess history, FileInfo file, string digest,
        Func<ServiceHistoryDirectory, Task> inspect)
    {
        var parent = Directory.CreateTempSubdirectory("migo-d5-reopen-");
        var target = new DirectoryInfo(Path.Combine(parent.FullName, "orders"));
        try
        {
            if (!ServiceHistoryCatalogProof.Open(history).RestoreOrders(file, digest, target))
                throw new ProofFailure("D5 could not recover the checked court order.");
            try
            {
                var recovered = ServiceHistoryCatalogProof.Open(history, target);
                if (recovered.Revision(A) != 4 || recovered.Revision(B) != 1 ||
                    !recovered.MatchesOrderBackup(digest))
                    throw new ProofFailure("D5 recovered a different order version.");
                await inspect(recovered);
            }
            finally { RemoveFixture(target); }
        }
        finally { parent.Delete(); }
    }

    internal static async Task RunAsync(Func<DirectoryInfo, Func<Task>, Task> inspect, CancellationToken ct)
    {
        var start = new ProcessStartInfo("dotnet")
        {
            UseShellExecute = false, RedirectStandardInput = true, RedirectStandardOutput = true,
            RedirectStandardError = true, CreateNoWindow = true
        };
        start.ArgumentList.Add(typeof(HistoryOrderProcess).Assembly.Location);
        start.ArgumentList.Add("--publish-history-order");
        start.Environment.Clear();
        foreach (var key in new[] { "PATH", "SystemRoot", "TEMP", "TMP", "TMPDIR" })
            if (Environment.GetEnvironmentVariable(key) is { } value) start.Environment[key] = value;
        using var child = Process.Start(start) ?? throw new ProofFailure("D5 order publisher failed to launch.");
        var errors = child.StandardError.BaseStream.CopyToAsync(Stream.Null);
        try
        {
            var name = await child.StandardOutput.ReadLineAsync(ct);
            if (name is null || !name.StartsWith("migo-d5-order-", StringComparison.Ordinal) ||
                name != Path.GetFileName(name)) throw new ProofFailure("D5 order provisioning failed.");
            var root = new DirectoryInfo(Path.Combine(Path.GetTempPath(), name));
            var reader = ServiceHistoryCatalogProof.Open(new NoDatabase(), root);
            void Expect(long revision)
            {
                if (reader.Revision(A) != revision || reader.Revision(B) != 1)
                    throw new ProofFailure("Unexpected D5 club order.");
            }
            Expect(1);
            if (reader.CaptureOrdersForHandover() is not null)
                throw new ProofFailure("D5 handover ignored the independent publisher's lease.");
            using (var candidate = File.OpenRead("infra/stand/d5-history-order-a.json"))
                if (reader.TryReload(A, 1, candidate))
                    throw new ProofFailure("D5 overwrote the other process's locked order.");
            Expect(1);
            var expected = 3;
            async Task PublishNext()
            {
                if (expected > 4) throw new ProofFailure("Unexpected D5 publication.");
                var signal = expected == 3 ? "3" : "4";
                await child.StandardInput.WriteAsync(signal.AsMemory(), ct);
                await child.StandardInput.FlushAsync(ct);
                if (await child.StandardOutput.ReadLineAsync(ct) != signal)
                    throw new ProofFailure("Missing D5 publication.");
                Expect(expected++);
            }
            await inspect(root, PublishNext);
            if (expected != 5) throw new ProofFailure("Incomplete D5 publications.");
        }
        finally
        {
            child.StandardInput.Close();
            using var shutdown = new CancellationTokenSource(TimeSpan.FromSeconds(3));
            try { await child.WaitForExitAsync(shutdown.Token); }
            catch (OperationCanceledException)
            {
                if (!child.HasExited) child.Kill(entireProcessTree: true);
                await child.WaitForExitAsync();
            }
            await errors;
        }
        if (child.ExitCode != 0 || await child.StandardOutput.ReadLineAsync(ct) is not null)
            throw new ProofFailure("D5 order publisher did not exit cleanly.");
    }

    internal static async Task<int> CheckAsync()
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var vault = Directory.CreateTempSubdirectory("migo-d5-orders-");
        var file = new FileInfo(Path.Combine(vault.FullName, "orders.json"));
        try { await CheckRecoveryAsync(file, limit.Token); }
        finally
        {
            File.Delete(file.FullName);
            vault.Delete();
        }
        Console.WriteLine("D5 independent publisher: A 1/3/4, B 1, cold desk 4/1, recovered after publisher exit.");
        return 0;
    }

    private static async Task CheckRecoveryAsync(FileInfo file, CancellationToken ct)
    {
        string? digest = null;
        IReadOnlyDictionary<Guid, HistoryOrderFile.Checkpoint>? captured = null;
        await RunAsync(async (root, publish) =>
        {
            var reader = ServiceHistoryCatalogProof.Open(new NoDatabase(), root);
            await publish();
            if (reader.Revision(A) != 3 || reader.Revision(B) != 1)
                throw new ProofFailure("Missing D5 orders before handover.");
            var resumed = ServiceHistoryCatalogProof.Resume(new NoDatabase(), root, reader);
            var before = resumed.CaptureOrdersForHandover();
            if (before is null || !reader.MatchesHandover(before))
                throw new ProofFailure("Missing D5 checkpoint before the second publication.");
            if (resumed.Revision(A) != 3 || resumed.Revision(B) != 1)
                throw new ProofFailure("D5 handover did not match the previous orders.");
            await publish();
            var fresh = ServiceHistoryCatalogProof.Open(new NoDatabase(), root);
            if (resumed.MatchesHandover(before) || reader.CaptureOrdersForHandover() is not { } after ||
                !resumed.MatchesHandover(after))
                throw new ProofFailure("D5 handover failed to detect a publication between checks.");
            if (fresh.Revision(A) != 4 || fresh.Revision(B) != 1 ||
                resumed.Revision(A) != 4 || resumed.Revision(B) != 1)
                throw new ProofFailure("D5 did not reopen the published court orders.");
            captured = after;
            digest = fresh.BackupOrders(file);
        }, ct);
        // The separate writer has exited and removed both original slots and the marker.
        await RecoverAsync(new NoDatabase(), file, digest ?? throw new ProofFailure("Missing order copy."), desk =>
        {
            if (!desk.MatchesHandover(captured)) throw new ProofFailure("Recovered a different D5 catalog.");
            return Task.CompletedTask;
        });
    }
}
