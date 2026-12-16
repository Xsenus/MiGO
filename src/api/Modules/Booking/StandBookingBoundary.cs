namespace MiGO.Api.Modules.Booking;

internal enum StandBookingChannel
{
    Web = 1,
    Crm,
    Telegram,
    Max
}

internal enum StandBookingScope
{
    None,
    ClubA,
    ClubB
}

// Ключ выбирает доверенный серверный код, а не данные заявки.
internal readonly record struct StandBookingEntryKey(StandBookingChannel Channel, StandBookingScope Scope);

internal enum StandBookingStatus
{
    OutsideFixture,
    SlotTaken,
    Accepted
}

internal sealed record StandBookingRequest(string Slot);

internal sealed record StandBookingReceipt(string Id, StandBookingChannel Channel);

internal readonly record struct StandBookingOutcome(StandBookingStatus Status, StandBookingReceipt? Receipt = null);

internal interface IStandBookingEntry
{
    StandBookingOutcome Submit(StandBookingRequest request);
}

internal static class StandBookingBoundary
{
    internal static void AddStandBookingBoundary(this IServiceCollection services)
    {
        // Писатель принадлежит модулю; его нельзя получить из DI или отдельного адаптера.
        var writer = new Writer();
        StandBookingChannel[] channels = [StandBookingChannel.Web, StandBookingChannel.Crm,
            StandBookingChannel.Telegram, StandBookingChannel.Max];
        StandBookingScope[] scopes = [StandBookingScope.ClubA, StandBookingScope.ClubB];
        foreach (var channel in channels)
        {
            foreach (var scope in scopes)
            {
                var key = new StandBookingEntryKey(channel, scope);
                services.AddKeyedSingleton<IStandBookingEntry>(key, new Entry(key, writer));
            }
        }
    }

    private sealed class Entry(StandBookingEntryKey key, Writer writer) : IStandBookingEntry
    {
        public StandBookingOutcome Submit(StandBookingRequest request) => writer.Submit(key, request);
    }

    private sealed class Writer
    {
        private StandBookingReceipt? _receipt;

        internal StandBookingOutcome Submit(StandBookingEntryKey caller, StandBookingRequest request)
        {
            // Локальный ID слота сам по себе ничего не разрешает, пока нет боевой авторизации и БД.
            if (caller.Scope != StandBookingScope.ClubA || request is not { Slot: "stand-slot-1" })
            {
                return new(StandBookingStatus.OutsideFixture);
            }

            // Один факт в памяти одного стенда: не транзакция, резерв ресурсов или проверка MIGO-103.
            var receipt = new StandBookingReceipt("stand-booking-1", caller.Channel);
            return Interlocked.CompareExchange(ref _receipt, receipt, null) is null
                ? new(StandBookingStatus.Accepted, receipt)
                : new(StandBookingStatus.SlotTaken);
        }
    }
}
