using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Optimisarr.Api.Security;

/// <summary>
/// Browser sessions: the cookie holds a random id, the server keeps only its HMAC under the admin
/// token and the expiry. Cookies are shared by every port and scheme of a host, so each install
/// names its own. Sign-out removes the entry; a changed token matches nothing.
/// </summary>
public sealed class AdminSessions
{
    public static readonly TimeSpan Lifetime = TimeSpan.FromDays(30);

    // shortcut: one JSON file rewritten per sign-in, capped; move to the database if sessions ever need listing.
    private const int Maximum = 100;

    private readonly string _path;
    private readonly byte[] _key;
    private readonly string _tokenMark;
    private readonly TimeProvider _clock;
    private readonly Dictionary<string, DateTimeOffset> _sessions = new(StringComparer.Ordinal);
    private readonly Lock _gate = new();
    private string _suffix = Convert.ToHexString(RandomNumberGenerator.GetBytes(8));

    public AdminSessions(string path, string adminToken, TimeProvider? clock = null)
    {
        _path = path;
        _key = Encoding.UTF8.GetBytes(adminToken);
        _clock = clock ?? TimeProvider.System;
        _tokenMark = Fingerprint("optimisarr-sessions");
        Load();
    }

    /// <summary>A Secure cookie cannot be replaced over plain HTTP, so the two schemes use different names.</summary>
    public string CookieName(bool secure) =>
        $"{AdminTokenAuth.SessionCookie}_{_suffix}{(secure ? "_secure" : "")}";

    public string Create()
    {
        var id = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
        lock (_gate)
        {
            var now = _clock.GetUtcNow();
            foreach (var expired in _sessions.Where(entry => entry.Value <= now).Select(entry => entry.Key).ToList())
            {
                _sessions.Remove(expired);
            }
            while (_sessions.Count >= Maximum)
            {
                _sessions.Remove(_sessions.MinBy(entry => entry.Value).Key);
            }
            _sessions[Fingerprint(id)] = now + Lifetime;
            Save();
        }
        return id;
    }

    public bool IsValid(string id)
    {
        lock (_gate)
        {
            return _sessions.TryGetValue(Fingerprint(id), out var expires) && expires > _clock.GetUtcNow();
        }
    }

    public void Revoke(string id)
    {
        lock (_gate)
        {
            if (_sessions.Remove(Fingerprint(id)))
            {
                Save();
            }
        }
    }

    private string Fingerprint(string value) =>
        Convert.ToHexString(HMACSHA256.HashData(_key, Encoding.UTF8.GetBytes(value)));

    private void Load()
    {
        try
        {
            var stored = File.Exists(_path)
                ? JsonSerializer.Deserialize<StoredSessions>(File.ReadAllText(_path))
                : null;
            if (!string.IsNullOrEmpty(stored?.Suffix)) _suffix = stored.Suffix;
            if (stored?.Token == _tokenMark)
            {
                foreach (var (session, expires) in stored.Sessions) _sessions[session] = expires;
            }
            else
            {
                // New install, or the token changed: keep the cookie name, and forget the old sessions so
                // changing the token back cannot revive them.
                Save();
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException)
        {
            // An unreadable session file only means signing in again.
        }
    }

    private void Save()
    {
        try
        {
            var temporary = _path + ".tmp";
            File.Delete(temporary);
            var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write };
            if (!OperatingSystem.IsWindows()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
            using (var stream = new FileStream(temporary, options))
            {
                JsonSerializer.Serialize(stream, new StoredSessions(_tokenMark, _suffix, _sessions));
            }
            File.Move(temporary, _path, overwrite: true);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            // Sessions still work in memory; they just do not survive a restart.
        }
    }

    private sealed record StoredSessions(string Token, string Suffix, Dictionary<string, DateTimeOffset> Sessions);
}
