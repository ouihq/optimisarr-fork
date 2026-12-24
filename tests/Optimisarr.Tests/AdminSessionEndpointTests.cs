using System.Net;
using System.Net.Http.Headers;
using Microsoft.AspNetCore.Mvc.Testing;

namespace Optimisarr.Tests;

[Collection(TokenedApiCollection.Name)]
public sealed class AdminSessionEndpointTests(AdminTokenAuthEndpointTests.TokenedApi api)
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
    public async Task Signing_out_revokes_the_session_the_browser_was_given()
    {
        var cookie = await SignIn();
        Assert.Equal(HttpStatusCode.OK, await WithCookie(HttpMethod.Get, "/api/settings", cookie));
        Assert.Equal(HttpStatusCode.BadRequest, await WithCookie(HttpMethod.Post, "/api/auth/session", cookie));

        Assert.Equal(HttpStatusCode.NoContent, await WithCookie(HttpMethod.Delete, "/api/auth/session", cookie));

        Assert.Equal(HttpStatusCode.Unauthorized, await WithCookie(HttpMethod.Get, "/api/settings", cookie));
    }

    [Fact]
    public async Task A_token_request_is_not_handed_a_cookie()
    {
        using var response = await Client().GetAsync("/api/settings");

        Assert.False(response.Headers.Contains("Set-Cookie"));
    }

    [Fact]
    public async Task Signing_in_over_https_uses_another_cookie_and_sign_out_clears_that_one()
    {
        var request = new HttpRequestMessage(HttpMethod.Post, "/api/auth/session");
        request.Headers.Add("X-Forwarded-Proto", "https");
        using var signedIn = await Client().SendAsync(request);
        var cookie = signedIn.Headers.GetValues("Set-Cookie").Single().Split(';')[0];
        Assert.EndsWith("_secure", cookie.Split('=')[0]);
        Assert.NotEqual((await SignIn()).Split('=')[0], cookie.Split('=')[0]);

        var signOut = new HttpRequestMessage(HttpMethod.Delete, "/api/auth/session");
        signOut.Headers.Add("Cookie", cookie);
        using var signedOut = await Client(token: false).SendAsync(signOut);

        Assert.StartsWith(cookie.Split('=')[0] + "=;", signedOut.Headers.GetValues("Set-Cookie").Single());
        Assert.Equal(HttpStatusCode.Unauthorized, await WithCookie(HttpMethod.Get, "/api/settings", cookie));
    }
}
