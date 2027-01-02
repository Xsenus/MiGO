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

    internal static void Record(TimeSpan total, TimeSpan acquire, TimeSpan tenant, TimeSpan candidates)
    {
        // Listeners run synchronously. A failed observer must never change an access decision.
        try
        {
            Total.Record(total.TotalSeconds);
            Acquire.Record(acquire.TotalSeconds);
            Tenant.Record(tenant.TotalSeconds);
            Candidates.Record(candidates.TotalSeconds);
        }
        catch (Exception) { /* Observability is best effort. Never log the exception or retry the read. */ }
    }
}
