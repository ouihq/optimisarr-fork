using System.Net;
using System.Net.Http.Headers;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.Http;
using Optimisarr.Api.Security;

namespace Optimisarr.Tests;

[Collection(TokenedApiCollection.Name)]
public sealed class AdminTokenThrottleEndpointTests(AdminTokenAuthEndpointTests.TokenedApi api)
{
    private HttpClient Client(bool token = true)
    {
        var client = api.CreateClient(new WebApplicationFactoryClientOptions { HandleCookies = false });
        if (token) client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", AdminTokenAuthEndpointTests.TokenedApi.Token);
        return client;
    }

    private async Task<string> SignIn()
    {
        using var response = await Client().PostAsync("/api/auth/session", null);
        Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
        return response.Headers.GetValues("Set-Cookie").Single().Split(';')[0];
    }

    [Fact]
    public async Task Repeated_wrong_tokens_are_throttled_without_touching_sessions()
    {
        var cookie = await SignIn();
        async Task<int> Send(string? authorization, string? session = null) => (await api.Server.SendAsync(context =>
        {
            context.Connection.RemoteIpAddress = IPAddress.Parse("192.0.2.77");
            context.Request.Method = "GET";
            context.Request.Path = "/api/settings";
            if (authorization is not null) context.Request.Headers.Authorization = authorization;
            if (session is not null) context.Request.Headers.Cookie = session;
        })).Response.StatusCode;

        for (var attempt = 0; attempt < AdminTokenFailures.Limit; attempt++)
        {
            Assert.Equal(401, await Send($"Bearer wrong-{attempt}"));
        }

        Assert.Equal(429, await Send($"Bearer {AdminTokenAuthEndpointTests.TokenedApi.Token}"));
        Assert.Equal(200, await Send(null, cookie));
    }
}
