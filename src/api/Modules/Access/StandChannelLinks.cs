using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace MiGO.Api.Modules.Access;

// Trusted configuration for the synthetic stand. Never deserialize from a launch or HTTP request.
internal sealed class StandChannelInstallation
{
    internal StandIdentityProvider Provider { get; }
    internal Guid Id { get; }
    internal Guid TenantId { get; }
    internal TimeSpan MaxAge { get; }
    private readonly byte[] key;
    private readonly Dictionary<long,Guid> subjects;

    internal StandChannelInstallation(StandIdentityProvider provider, Guid id, Guid tenantId, TimeSpan maxAge,
        ReadOnlySpan<byte> botToken, IReadOnlyDictionary<long,Guid> knownSubjects)
    {
        if (provider is not (StandIdentityProvider.Telegram or StandIdentityProvider.Max) ||
            id == Guid.Empty || tenantId == Guid.Empty || maxAge <= TimeSpan.Zero || botToken.IsEmpty)
            throw new ArgumentException("Invalid channel registration");
        Provider = provider;
        Id = id;
        TenantId = tenantId;
        MaxAge = maxAge;
        subjects = new(knownSubjects);
        if (subjects.Any(x => x.Key <= 0 || x.Value == Guid.Empty) ||
            subjects.Values.Distinct().Count() != subjects.Count)
            throw new ArgumentException("Invalid channel subjects");
        key = HMACSHA256.HashData("WebAppData"u8, botToken);
    }

    internal bool SharesKey(StandChannelInstallation other) =>
        CryptographicOperations.FixedTimeEquals(key, other.key);

    internal bool Matches(ReadOnlySpan<byte> text, ReadOnlySpan<byte> tag) =>
        CryptographicOperations.FixedTimeEquals(HMACSHA256.HashData(key, text), tag);

    internal bool Contains(Guid subjectId) => subjects.ContainsValue(subjectId);

    internal StandExternalIdentity Subject(long userId) => new(Provider, Id, subjects.GetValueOrDefault(userId));
}

// A signed launch can confirm only a pre-existing, short-lived intent of a current stand session.
// This adapter has no endpoint, transport, account creation, session issuance or grant capability.
internal sealed class StandChannelLinks(StandIdentityBoundary boundary, IEnumerable<StandChannelInstallation> registrations)
{
    private readonly StandChannelVerifier verifier = new(registrations);

    internal bool Confirm(StandSessionSelection selection, Guid intentId, StandIdentityProvider provider,
        Guid installationId, string? initData) => boundary.ConfirmLink(selection, intentId,
            verifier.Verify(selection, intentId, provider, installationId, initData));
}

internal sealed class StandChannelVerifier
{
    private readonly Dictionary<(StandIdentityProvider Provider, Guid Id), StandChannelInstallation> installations = new();
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);
    private static readonly JsonDocumentOptions UserOptions = new() { AllowDuplicateProperties = false, MaxDepth = 8 };

    internal StandChannelVerifier(IEnumerable<StandChannelInstallation> registrations)
    {
        foreach (var registration in registrations)
        {
            // The two providers use the same token-based verification scheme. No shared verification key.
            if (installations.Values.Any(registration.SharesKey) ||
                !installations.TryAdd((registration.Provider,registration.Id), registration))
                throw new ArgumentException("Ambiguous channel registration");
        }
    }

    internal bool Registered(Guid tenant, StandExternalIdentity identity) =>
        installations.TryGetValue((identity.Provider,identity.InstallationId), out var route) &&
        route.TenantId == tenant && route.Contains(identity.SubjectId);

    internal StandVerifiedLink? Verify(StandSessionSelection selection, Guid intentId, StandIdentityProvider provider,
        Guid installationId, string? initData)
    {
        if (!selection.Scope.Valid || selection.SessionId == Guid.Empty || intentId == Guid.Empty ||
            !installations.TryGetValue((provider,installationId), out var route) ||
            route.TenantId != selection.Scope.TenantId || initData is not { Length: > 0 and <= 16384 })
            return null;
        try
        {
            var fields = Parse(initData);
            if (fields is null || !fields.Remove("hash", out var hash) || hash.Length != 64 ||
                !hash.All(char.IsAsciiHexDigit)) return null;
            var tag = Convert.FromHexString(hash);
            // Hash the original decoded values exactly once. Even unknown fields and a provider
            // signature, if present, remain in the signed text for the bot-token protocol.
            var text = string.Join('\n', fields.Select(pair => $"{pair.Key}={pair.Value}"));
            if (!route.Matches(StrictUtf8.GetBytes(text), tag) ||
                !fields.TryGetValue("start_param", out var start) || start != intentId.ToString("N") ||
                !fields.TryGetValue("auth_date", out var date) ||
                !long.TryParse(date, NumberStyles.None, CultureInfo.InvariantCulture, out long seconds) ||
                seconds is <= 0 or > 253402300799 || !fields.TryGetValue("user", out var user))
                return null;
            var issued = DateTimeOffset.FromUnixTimeSeconds(seconds);
            if (DateTimeOffset.MaxValue - issued < route.MaxAge) return null;
            using var doc = JsonDocument.Parse(user, UserOptions);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("id", out var id) ||
                id.ValueKind != JsonValueKind.Number || !id.TryGetInt64(out long userId) || userId <= 0 ||
                root.TryGetProperty("is_bot", out var bot) && bot.ValueKind != JsonValueKind.False)
                return null;
            var identity = route.Subject(userId);
            if (!identity.Valid) return null;
            // Keep no launch data. The boundary rechecks trusted time, exact session, membership,
            // intent and identity, then consumes the event once while holding its lock.
            return new StandVerifiedLink(new Guid(SHA256.HashData(tag).AsSpan(0,16)), intentId, identity,
                issued, issued + route.MaxAge);
        }
        catch (Exception ex) when (ex is DecoderFallbackException or JsonException)
        {
            return null;
        }
    }

    private static SortedDictionary<string,string>? Parse(string data)
    {
        var fields = new SortedDictionary<string,string>(StringComparer.Ordinal);
        foreach (var pair in data.Split('&'))
        {
            int split = pair.IndexOf('=');
            if (split <= 0 || fields.Count >= 64) return null;
            var name = pair[..split];
            if (!name.All(ch => char.IsAsciiLetterOrDigit(ch) || ch == '_')) return null;
            var value = Decode(pair.AsSpan(split + 1));
            if (value is null || !fields.TryAdd(name, value)) return null;
        }
        return fields;
    }

    private static string? Decode(ReadOnlySpan<char> encoded)
    {
        // Form encoding, with strict UTF-8. Reject broken escapes and field separators
        // instead of silently substituting bytes in the signed text.
        var bytes = new byte[encoded.Length];
        int count = 0;
        for (int i = 0; i < encoded.Length; i++)
        {
            char ch = encoded[i];
            if (ch == '%')
            {
                if (i + 2 >= encoded.Length || !byte.TryParse(encoded.Slice(i+1,2), NumberStyles.AllowHexSpecifier,
                        CultureInfo.InvariantCulture, out bytes[count])) return null;
                i += 2;
            }
            else
            {
                if (!char.IsAscii(ch)) return null;
                bytes[count] = (byte)(ch == '+' ? ' ' : ch);
            }
            if (bytes[count++] is 0 or 10 or 13) return null;
        }
        return StrictUtf8.GetString(bytes, 0, count);
    }
}
