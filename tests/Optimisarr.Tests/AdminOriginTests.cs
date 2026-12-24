using Microsoft.AspNetCore.Http;
using Optimisarr.Api.Security;

namespace Optimisarr.Tests;

public sealed class AdminOriginTests
{
    [Theory]
    [InlineData("POST", "nas:8787", "http://nas:8787", null, null, true)]
    [InlineData("POST", "nas:8787", null, null, null, true)]
    [InlineData("POST", "nas:8787", "http://nas:9000", null, null, false)]
    [InlineData("POST", "nas:8787", "http://evil.example", null, null, false)]
    [InlineData("POST", "nas:8787", "null", null, null, false)]
    [InlineData("POST", "media.example", "https://media.example", null, null, true)]
    [InlineData("POST", "optimisarr:8787", "https://media.example", "media.example", null, true)]
    [InlineData("POST", "optimisarr:8787", "https://media.example", null, "same-origin", true)]
    [InlineData("POST", "nas:8787", "http://nas:8787", null, "same-site", false)]
    [InlineData("GET", "nas:8787", "http://evil.example", null, null, true)]
    public void Cookie_requests_must_come_from_this_server(
        string method, string host, string? origin, string? forwardedHost, string? fetchSite, bool allowed)
    {
        var request = new DefaultHttpContext().Request;
        request.Method = method;
        request.Path = "/api/jobs/clear";
        request.Host = new HostString(host);
        if (origin is not null) request.Headers.Origin = origin;
        if (forwardedHost is not null) request.Headers["X-Forwarded-Host"] = forwardedHost;
        if (fetchSite is not null) request.Headers["Sec-Fetch-Site"] = fetchSite;

        Assert.Equal(allowed, AdminTokenAuth.IsAllowedOrigin(request));
    }

    [Fact]
    public void A_hub_connection_from_another_page_is_refused_even_as_a_get()
    {
        var request = new DefaultHttpContext().Request;
        request.Method = "GET";
        request.Path = "/hubs/jobs";
        request.Host = new HostString("nas:8787");
        request.Headers.Origin = "http://nas:9000";

        Assert.False(AdminTokenAuth.IsAllowedOrigin(request));
    }

    [Theory]
    [InlineData("nas", "8443", true)]
    [InlineData("nas:8443", null, true)]
    [InlineData("nas", null, false)]
    [InlineData("nas", "9000", false)]
    public void A_proxy_may_give_the_port_beside_the_forwarded_host(string forwardedHost, string? forwardedPort, bool allowed)
    {
        var request = new DefaultHttpContext().Request;
        request.Method = "POST";
        request.Host = new HostString("optimisarr", 8787);
        request.Headers.Origin = "https://nas:8443";
        request.Headers["X-Forwarded-Host"] = forwardedHost;
        if (forwardedPort is not null) request.Headers["X-Forwarded-Port"] = forwardedPort;

        Assert.Equal(allowed, AdminTokenAuth.IsAllowedOrigin(request));
    }
}
