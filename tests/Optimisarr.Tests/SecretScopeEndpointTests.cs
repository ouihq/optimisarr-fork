using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Optimisarr.Api.Security;

namespace Optimisarr.Tests;

[Collection(TokenedApiCollection.Name)]
public sealed class SecretScopeEndpointTests(AdminTokenAuthEndpointTests.TokenedApi api)
{
    private HttpClient Client()
    {
        var client = api.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", AdminTokenAuthEndpointTests.TokenedApi.Token);
        return client;
    }

    [Theory]
    [InlineData("/api/arr-connections", "apiKey", "Radarr")]
    [InlineData("/api/activity-watchers", "apiToken", "Plex")]
    [InlineData("/api/notification-targets", "token", "Ntfy")]
    public async Task A_new_address_needs_the_secret_again(string route, string field, string type)
    {
        var client = Client();
        Dictionary<string, object?> Body(string url, string? secret) => new()
        {
            ["name"] = "Secret scope " + route, ["type"] = type, ["baseUrl"] = url, ["url"] = url,
            ["enabled"] = false, [field] = secret
        };
        var created = await client.PostAsJsonAsync(route, Body("http://secret-scope:1000", "keep-me"));
        created.EnsureSuccessStatusCode();
        var id = (await created.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetInt32();
        try
        {
            var moved = await client.PutAsJsonAsync($"{route}/{id}", Body("http://elsewhere:1000", null));
            Assert.Equal(HttpStatusCode.BadRequest, moved.StatusCode);
            Assert.Contains(SecretScope.ErrorCode, await moved.Content.ReadAsStringAsync());

            if (route == "/api/activity-watchers")
            {
                var tested = await client.PostAsJsonAsync("/api/connect/test", new { type, baseUrl = "http://elsewhere:1000", id });
                Assert.Equal(HttpStatusCode.BadRequest, tested.StatusCode);
            }

            (await client.PutAsJsonAsync($"{route}/{id}", Body("http://secret-scope:1000/path", null))).EnsureSuccessStatusCode();
            (await client.PutAsJsonAsync($"{route}/{id}", Body("http://elsewhere:1000", "new-one"))).EnsureSuccessStatusCode();

            // The export leaves the secret out unless it is asked for.
            var redacted = await client.GetStringAsync("/api/settings/export");
            Assert.DoesNotContain("new-one", redacted);
            Assert.Contains("new-one", await client.GetStringAsync("/api/settings/export?includeSecrets=true"));
        }
        finally
        {
            await client.DeleteAsync($"{route}/{id}");
        }
    }
}
