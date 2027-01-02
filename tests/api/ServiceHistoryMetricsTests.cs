using System.Diagnostics.Metrics;
using MiGO.Api.Modules.Access;
using MiGO.Api.Modules.Booking;
using Npgsql;
using Xunit;

namespace MiGO.Api.Tests;

public sealed class ServiceHistoryMetricsTests
{
    private static MeterListener Listen(MeasurementCallback<double> capture)
    {
        var listener = new MeterListener();
        listener.InstrumentPublished = (instrument, target) =>
        {
            if (instrument.Meter.Name == "MiGO.Booking.History")
                target.EnableMeasurementEvents(instrument);
        };
        listener.SetMeasurementEventCallback(capture);
        listener.Start();
        return listener;
    }

    [Fact]
    public void TimingsHaveFixedNamesSecondsAndNoTags()
    {
        var values = new List<(Instrument Instrument, double Seconds, int Tags)>();
        using var listener = Listen((instrument, value, tags, _) => values.Add((instrument, value, tags.Length)));
        ServiceHistoryMetrics.Record(TimeSpan.FromMilliseconds(30), new ServiceHistoryMetrics.Phases
        {
            Acquire = TimeSpan.FromMilliseconds(1), Tenant = TimeSpan.FromMilliseconds(2),
            Candidates = TimeSpan.FromMilliseconds(5), Route = TimeSpan.FromMilliseconds(3),
            Permission = TimeSpan.FromMilliseconds(4), Recorder = TimeSpan.FromMilliseconds(6)
        });
        Assert.Equal(7, values.Count);
        Assert.All(values, point =>
        {
            Assert.IsType<Histogram<double>>(point.Instrument);
            Assert.Equal("s", point.Instrument.Unit);
            Assert.Empty(point.Instrument.Tags ?? []);
            Assert.Empty(point.Instrument.Meter.Tags ?? []);
            Assert.Equal(0, point.Tags);
        });
        var samples = values.ToDictionary(point => point.Instrument.Name, point => point.Seconds);
        Assert.Equal(.030, samples["migo.booking.history.duration"]);
        Assert.Equal(.001, samples["migo.booking.history.connection.duration"]);
        Assert.Equal(.002, samples["migo.booking.history.tenant_entry.duration"]);
        Assert.Equal(.005, samples["migo.booking.history.candidates.duration"]);
        Assert.Equal(.003, samples["migo.booking.history.route.duration"]);
        Assert.Equal(.004, samples["migo.booking.history.permission.duration"]);
        Assert.Equal(.006, samples["migo.booking.history.recorder.duration"]);
    }

    [Fact]
    public void ObserverFailureDoesNotEscapeOrRetry()
    {
        var calls = 0;
        using var listener = Listen((_, _, _, _) =>
        {
            calls++;
            throw new InvalidOperationException("observer failed");
        });
        ServiceHistoryMetrics.Record(TimeSpan.FromSeconds(1), default);
        Assert.Equal(1, calls);
    }

    [Fact]
    public async Task InvalidOrCancelledReadsDoNotPublishDurations()
    {
        var calls = 0;
        using var listener = Listen((_, _, _, _) => calls++);
        await using var resolver = NpgsqlDataSource.Create("Host=localhost");
        await using var reader = NpgsqlDataSource.Create("Host=localhost");
        var history = new PostgresServiceBookingHistory(resolver, reader);
        var actor = new VerifiedVenueCalendarContext("fixture-a", new(Guid.NewGuid(), new(Guid.NewGuid(), Guid.NewGuid())));
        var query = new ServiceHistoryQuery(Guid.NewGuid(), Guid.NewGuid(), null, null);
        Assert.Null(await history.FindAsync(actor, default, default));
        Assert.Null(await history.FindAsync(default, query, default));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            history.FindAsync(actor, query, new CancellationToken(true)).AsTask());
        Assert.Equal(0, calls);
    }
}
