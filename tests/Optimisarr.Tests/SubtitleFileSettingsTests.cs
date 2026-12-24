using System.Net;
using System.Net.Http.Json;
using System.Text.Json.Nodes;

namespace Optimisarr.Tests;

/// <summary>The settings for saving subtitles as files are saved, returned, exported, validated and off by default.</summary>
[Collection(TokenedApiCollection.Name)]
public sealed class SubtitleFileSettingsTests(AdminTokenAuthEndpointTests.TokenedApi api)
{
    [Fact]
    public async Task The_settings_round_trip_and_removal_needs_saving()
    {
        using var client = api.CreateClient();
        client.DefaultRequestHeaders.Authorization = new("Bearer", AdminTokenAuthEndpointTests.TokenedApi.Token);
        var path = Directory.CreateDirectory(Path.Combine(api.LibraryDirectory, "subtitles-" + Guid.NewGuid().ToString("N"))).FullName;
        var body = new Dictionary<string, object?> { ["name"] = "Subtitle films", ["path"] = path, ["mediaType"] = "Film", ["ruleProfile"] = "TrackCleanup" };
        using var plain = await client.PostAsJsonAsync("/api/libraries", body);
        Assert.Equal(HttpStatusCode.Created, plain.StatusCode);
        var created = JsonNode.Parse(await plain.Content.ReadAsStringAsync())!;
        var id = created["id"]!.GetValue<int>();
        try
        {
            Assert.Equal((false, false, null), Settings(created));

            Assert.Equal((true, true, "eng, fra"), Settings(await PutAsync(true, true, " EN, fre")));
            Assert.Equal((false, false, "eng"), Settings(await PutAsync(false, true, "eng")));

            using var refused = await client.PutAsJsonAsync($"/api/libraries/{id}",
                new Dictionary<string, object?>(body) { ["saveSubtitleFiles"] = true, ["saveSubtitleLanguages"] = "nonsense" });
            Assert.Equal(HttpStatusCode.BadRequest, refused.StatusCode);
        }
        finally { await client.DeleteAsync($"/api/libraries/{id}"); }

        async Task<JsonNode> PutAsync(bool save, bool remove, string languages)
        {
            using var response = await client.PutAsJsonAsync($"/api/libraries/{id}", new Dictionary<string, object?>(body)
            {
                ["saveSubtitleFiles"] = save, ["removeSavedSubtitles"] = remove, ["saveSubtitleLanguages"] = languages,
            });
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            return JsonNode.Parse(await response.Content.ReadAsStringAsync())!;
        }
    }

    private static (bool, bool, string?) Settings(JsonNode library) =>
        (library["saveSubtitleFiles"]!.GetValue<bool>(), library["removeSavedSubtitles"]!.GetValue<bool>(), library["saveSubtitleLanguages"]?.GetValue<string>());
}
