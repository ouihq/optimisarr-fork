using Optimisarr.Api.Security;

namespace Optimisarr.Tests;

public sealed class AdminSessionsTests : IDisposable
{
    private readonly string _directory = Directory.CreateTempSubdirectory("optimisarr-security-").FullName;

    public void Dispose() => Directory.Delete(_directory, recursive: true);
    private readonly StepClock _clock = new();

    private sealed class StepClock : TimeProvider
    {
        public DateTimeOffset Now = DateTimeOffset.UnixEpoch;
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private AdminSessions Sessions(string token = "secret") => new(Path.Combine(_directory, "sessions.json"), token, _clock);

    [Fact]
    public void Sessions_are_random_survive_a_restart_and_expire()
    {
        var first = Sessions().Create();
        var reopened = Sessions();

        Assert.NotEqual(first, reopened.Create());
        Assert.True(reopened.IsValid(first));
        Assert.DoesNotContain(first, File.ReadAllText(Path.Combine(_directory, "sessions.json")));

        _clock.Now += AdminSessions.Lifetime;
        Assert.False(reopened.IsValid(first));
    }

    [Fact]
    public void A_revoked_session_stays_revoked_after_a_restart()
    {
        var sessions = Sessions();
        var id = sessions.Create();
        sessions.Revoke(id);

        Assert.False(sessions.IsValid(id));
        Assert.False(Sessions().IsValid(id));
    }

    [Fact]
    public void Changing_the_admin_token_ends_every_session_even_if_it_is_changed_back()
    {
        var id = Sessions().Create();

        Assert.False(Sessions("other").IsValid(id));
        Assert.False(Sessions().IsValid(id));
    }

    [Fact]
    public void Each_install_and_scheme_has_its_own_cookie_name_that_survives_restarts()
    {
        var sessions = Sessions();
        var other = new AdminSessions(Path.Combine(_directory, "other.json"), "secret", _clock);

        Assert.NotEqual(sessions.CookieName(secure: false), sessions.CookieName(secure: true));
        Assert.NotEqual(sessions.CookieName(secure: false), other.CookieName(secure: false));
        Assert.Equal(sessions.CookieName(secure: false), Sessions("changed").CookieName(secure: false));
    }

    [Fact]
    public void The_cookie_name_holds_when_the_session_file_cannot_be_written()
    {
        var sessions = new AdminSessions(Path.Combine(_directory, "missing", "sessions.json"), "secret", _clock);
        var name = sessions.CookieName(secure: false);

        Assert.True(sessions.IsValid(sessions.Create()));
        Assert.Equal(name, sessions.CookieName(secure: false));
    }
}
