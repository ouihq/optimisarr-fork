using System.Net;
using System.Net.Http.Headers;
using Microsoft.AspNetCore.Mvc.Testing;

namespace Optimisarr.Tests;

[Collection(TokenedApiCollection.Name)]
public sealed class AdminOriginEndpointTests(AdminTokenAuthEndpointTests.TokenedApi api)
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

    private async Task<HttpStatusCode> WithCookie(HttpMethod method, string path, string cookie, string? origin = null)
    {
        var request = new HttpRequestMessage(method, path);
        request.Headers.Add("Cookie", cookie);
        if (origin is not null) request.Headers.Add("Origin", origin);
        using var response = await Client(token: false).SendAsync(request);
        return response.StatusCode;
    }

    [Fact]
    public async Task Another_page_cannot_act_with_the_cookie()
    {
        var cookie = await SignIn();

        Assert.Equal(HttpStatusCode.Forbidden,
            await WithCookie(HttpMethod.Delete, "/api/auth/session", cookie, "http://localhost:9999"));
        Assert.Equal(HttpStatusCode.NoContent,
            await WithCookie(HttpMethod.Delete, "/api/auth/session", cookie, "http://localhost"));
    }
}
