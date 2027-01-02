using System.Diagnostics.Metrics;

namespace MiGO.Api.Modules.Booking;

// Completed, authorized reads only. The instruments carry neither request tags nor result counts.
internal static class ServiceHistoryMetrics
{
    internal const string Name = "MiGO.Booking.History";
    private static readonly Meter Meter = new(Name);
    private static readonly Histogram<double> Total = Meter.CreateHistogram<double>(
        "migo.booking.history.duration", "s", "History lookup including route, access checks and transaction cleanup.");
    private static readonly Histogram<double> Acquire = Meter.CreateHistogram<double>(
        "migo.booking.history.connection.duration", "s", "Obtaining the reader connection, including opening if needed.");
    private static readonly Histogram<double> Tenant = Meter.CreateHistogram<double>(
        "migo.booking.history.tenant_entry.duration", "s", "Binding the session and acquiring the tenant lock.");
    private static readonly Histogram<double> Candidates = Meter.CreateHistogram<double>(
        "migo.booking.history.candidates.duration", "s", "Selecting and checking candidate price documents.");

    private static readonly Histogram<double> Route = Meter.CreateHistogram<double>(
        "migo.booking.history.route.duration", "s", "Resolving the registered club on the resolver pool.");
    private static readonly Histogram<double> Permission = Meter.CreateHistogram<double>(
        "migo.booking.history.permission.duration", "s", "Combined duration of both live permission checks.");
    private static readonly Histogram<double> Recorder = Meter.CreateHistogram<double>(
        "migo.booking.history.recorder.duration", "s", "Verifying the receipt, audit and outbox chain.");

    internal struct Phases
    {
        internal TimeSpan Acquire, Tenant, Candidates, Route, Permission, Recorder;
    }

    internal static void Record(TimeSpan total, in Phases phases)
    {
        // Listeners run synchronously. A failed observer must never change an access decision.
        try
        {
            Total.Record(total.TotalSeconds);
            Acquire.Record(phases.Acquire.TotalSeconds);
            Tenant.Record(phases.Tenant.TotalSeconds);
            Candidates.Record(phases.Candidates.TotalSeconds);
            Route.Record(phases.Route.TotalSeconds);
            Permission.Record(phases.Permission.TotalSeconds);
            Recorder.Record(phases.Recorder.TotalSeconds);
        }
        catch (Exception) { /* Observability is best effort. Never log the exception or retry the read. */ }
    }
}
