using System.Text.Json;
using System.Text.Json.Serialization;

namespace MiGO.Api.Modules.Booking;

// A complete server-side input for initial load or a single-club reorder.
// Never derive a path, tenant scope or a grant from a browser request.
internal static class ServiceHistoryCatalog
{
    private sealed record Document(int Version, HistoryVenue[] Venues);
    private const int MaxBytes = 512 * 1024;
    private static readonly JsonSerializerOptions Format = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        AllowDuplicateProperties = false,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        RespectNullableAnnotations = true,
        RespectRequiredConstructorParameters = true,
        MaxDepth = 5
    };

    internal static ServiceHistoryDirectory Load(IServiceHistoryAccess history, Stream source,
        DirectoryInfo? sharedOrders = null) => Read(history, source, sharedOrders, null);

    internal static ServiceHistoryDirectory Resume(IServiceHistoryAccess history, Stream source,
        DirectoryInfo sharedOrders, IReadOnlyDictionary<Guid, HistoryOrderFile.Checkpoint> handover)
    {
        ArgumentNullException.ThrowIfNull(handover);
        return Read(history, source, sharedOrders, handover);
    }

    private static ServiceHistoryDirectory Read(IServiceHistoryAccess history, Stream source,
        DirectoryInfo? sharedOrders, IReadOnlyDictionary<Guid, HistoryOrderFile.Checkpoint>? handover)
    {
        var length = source.CanRead && source.CanSeek && source.Position == 0 ? source.Length : 0;
        if (length is not (> 0 and <= MaxBytes))
            throw new InvalidDataException("Expected a complete venue directory.");
        var bytes = new byte[(int)length];
        source.ReadExactly(bytes);
        if (source.ReadByte() != -1) throw new InvalidDataException("Venue directory changed during loading.");
        try
        {
            var data = JsonSerializer.Deserialize<Document>(bytes, Format);
            if (data is not { Version: 1, Venues.Length: > 0 } ||
                data.Venues.Any(v => v is null || !v.Valid || v.Name != v.Name.Trim() ||
                    v.Zone is not ("Europe/Berlin" or "Asia/Novosibirsk" or "UTC")))
                throw new InvalidDataException("Expected a supported v1 venue directory.");
            return new ServiceHistoryDirectory(history, data.Venues, sharedOrders, handover);
        }
        catch (Exception ex) when (ex is JsonException or ArgumentException)
        {
            throw new InvalidDataException("Invalid or ambiguous venue directory.");
        }
    }
}
