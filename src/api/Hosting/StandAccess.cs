using System.Net;

namespace MiGO.Api.Hosting;

internal static class StandAccess
{
    internal const string DefaultUrl = "http://127.0.0.1:5080";

    internal static string ValidateBinding(IConfiguration configuration)
    {
        // Альтернативные Kestrel endpoints и порты могут обойти или дополнять urls.
        if (configuration.GetSection("Kestrel:Endpoints").Exists() ||
            HasValue(configuration["HTTP_PORTS"]) || HasValue(configuration["HTTPS_PORTS"]) ||
            (HasValue(configuration["ForwardedHeaders_Enabled"]) &&
                !string.Equals(configuration["ForwardedHeaders_Enabled"], "false", StringComparison.OrdinalIgnoreCase)))
        {
            throw new InvalidOperationException(
                "Synthetic stand only permits direct loopback URLs; alternative bindings and forwarding are disabled.");
        }

        var normalized = new List<string>();
        foreach (var address in (configuration["urls"] ?? DefaultUrl).Split(';', StringSplitOptions.TrimEntries))
        {
            if (!Uri.TryCreate(address, UriKind.Absolute, out var uri) ||
                uri.Scheme != Uri.UriSchemeHttp || !IsLoopbackHost(uri.Host) ||
                uri.AbsolutePath != "/" || uri.UserInfo.Length != 0 ||
                uri.Query.Length != 0 || uri.Fragment.Length != 0)
            {
                throw new InvalidOperationException("Synthetic stand refuses a non-loopback or invalid URL.");
            }

            normalized.Add(uri.GetLeftPart(UriPartial.Authority));
        }

        // Передаём Kestrel только нормализованные адреса, которые уже проверили.
        return string.Join(';', normalized);
    }

    internal static bool IsDirectLoopback(HttpContext context) =>
        IsLoopbackIp(context.Connection.LocalIpAddress) &&
        IsLoopbackIp(context.Connection.RemoteIpAddress) &&
        IsLoopbackHost(context.Request.Host.Host) &&
        !context.Request.Headers.Keys.Any(IsProxyHeader);

    private static bool HasValue(string? value) => !string.IsNullOrWhiteSpace(value);

    private static bool IsLoopbackHost(string host) =>
        string.Equals(host, "localhost", StringComparison.OrdinalIgnoreCase) ||
        (IPAddress.TryParse(host.Trim('[', ']'), out var address) && IsLoopbackIp(address));

    private static bool IsLoopbackIp(IPAddress? address) =>
        address is not null &&
        IPAddress.IsLoopback(address.IsIPv4MappedToIPv6 ? address.MapToIPv4() : address);

    private static bool IsProxyHeader(string name) =>
        name.Equals("Forwarded", StringComparison.OrdinalIgnoreCase) ||
        name.Equals("Via", StringComparison.OrdinalIgnoreCase) ||
        name.Equals("X-Real-IP", StringComparison.OrdinalIgnoreCase) ||
        name.StartsWith("X-Forwarded-", StringComparison.OrdinalIgnoreCase) ||
        name.StartsWith("X-Original-", StringComparison.OrdinalIgnoreCase);
}
