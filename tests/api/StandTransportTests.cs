using System.Net;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using MiGO.Api.Hosting;
using Xunit;

namespace MiGO.Api.Tests;

public sealed class StandTransportTests
{
    [Theory]
    [InlineData("http://127.0.0.1:5080")]
    [InlineData("http://[::1]:0")]
    [InlineData("http://localhost:5080;http://127.0.0.2:5081")]
    public void BindingPermitsOnlyExplicitLoopback(string value) =>
        Assert.Equal(value, StandAccess.ValidateBinding(Configuration("urls", value)));

    [Theory]
    [InlineData("urls", "http://0.0.0.0:5080")]
    [InlineData("urls", "http://[::]:5080")]
    [InlineData("urls", "http://+:5080")]
    [InlineData("urls", "http://*:5080")]
    [InlineData("urls", "http://127.0.0.1:5080;http://192.0.2.1:5081")]
    [InlineData("urls", "http://localhost.example:5080")]
    [InlineData("urls", "https://127.0.0.1:5080")]
    [InlineData("http_ports", "5080")]
    [InlineData("https_ports", "5080")]
    [InlineData("Kestrel:Endpoints:Default:Url", "http://127.0.0.1:5080")]
    [InlineData("forwardedheaders_enabled", "true")]
    public void BindingFailsClosedForOverrides(string key, string value) =>
        Assert.Throws<InvalidOperationException>(() => StandAccess.ValidateBinding(Configuration(key, value)));

    [Theory]
    [InlineData("127.0.0.1", "127.0.0.1", "localhost", null, true)]
    [InlineData("::1", "::1", "[::1]:1234", null, true)]
    [InlineData("::ffff:127.0.0.1", "::ffff:127.0.0.1", "127.0.0.1", null, true)]
    [InlineData(null, "127.0.0.1", "localhost", null, false)]
    [InlineData("127.0.0.1", "192.0.2.1", "localhost", null, false)]
    [InlineData("192.0.2.1", "127.0.0.1", "localhost", null, false)]
    [InlineData("127.0.0.1", "::ffff:192.0.2.1", "localhost", null, false)]
    [InlineData("127.0.0.1", "127.0.0.1", "external.example", null, false)]
    [InlineData("127.0.0.1", "127.0.0.1", "localhost", "Forwarded", false)]
    [InlineData("127.0.0.1", "127.0.0.1", "localhost", "X-Forwarded-For", false)]
    [InlineData("127.0.0.1", "127.0.0.1", "localhost", "x-Original-Host", false)]
    [InlineData("127.0.0.1", "127.0.0.1", "localhost", "Via", false)]
    public void TransportRejectsMissingAndNonLocalAddressesAndForwarding(
        string? local, string? remote, string host, string? proxyHeader, bool allowed)
    {
        var context = new DefaultHttpContext();
        context.Connection.LocalIpAddress = local is null ? null : IPAddress.Parse(local);
        context.Connection.RemoteIpAddress = remote is null ? null : IPAddress.Parse(remote);
        context.Request.Host = new HostString(host);
        if (proxyHeader is not null)
        {
            context.Request.Headers[proxyHeader] = "synthetic";
        }

        Assert.Equal(allowed, StandAccess.IsDirectLoopback(context));
    }

    private static IConfiguration Configuration(string key, string value) =>
        new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { [key] = value }).Build();
}
