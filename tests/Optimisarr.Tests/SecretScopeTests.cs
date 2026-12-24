using Optimisarr.Api.Security;

namespace Optimisarr.Tests;

public sealed class SecretScopeTests
{
    [Theory]
    [InlineData("http://nas:8989", "http://NAS:8989/sonarr", true)]
    [InlineData("http://nas", "http://nas:80", true)]
    [InlineData("http://nas:8989", "https://nas:8989", false)]
    [InlineData("http://nas:8989", "http://nas:7878", false)]
    [InlineData("http://nas:8989", "http://other:8989", false)]
    public void A_saved_secret_belongs_to_scheme_host_and_port(string saved, string next, bool same) =>
        Assert.Equal(same, SecretScope.SameServer(saved, next));
}
