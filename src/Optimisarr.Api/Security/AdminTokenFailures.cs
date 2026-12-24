using System.Security.Cryptography;
using System.Text;

namespace Optimisarr.Api.Security;

/// <summary>
/// Counts different wrong admin tokens per client address, so a stale client repeating its old token
/// does not block anyone. Only token attempts are refused while an address is blocked: session
/// cookies, webhooks and workers carry on. Behind a reverse proxy every client shares the proxy's
/// address; forwarded-for headers are not trusted because a caller can forge them.
/// </summary>
public sealed class AdminTokenFailures(TimeProvider? clock = null)
{
    public const int Limit = 10;
    public static readonly TimeSpan Window = TimeSpan.FromMinutes(1);

    private readonly TimeProvider _clock = clock ?? TimeProvider.System;
    private readonly Dictionary<string, (DateTimeOffset Started, HashSet<string> Tokens)> _failures = new(StringComparer.Ordinal);
    private readonly Lock _gate = new();

    public bool IsBlocked(string client)
    {
        lock (_gate)
        {
            return _failures.TryGetValue(client, out var entry)
                && entry.Tokens.Count >= Limit
                && _clock.GetUtcNow() - entry.Started < Window;
        }
    }

    public void Record(string client, string wrongToken)
    {
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(wrongToken)));
        lock (_gate)
        {
            var now = _clock.GetUtcNow();
            foreach (var expired in _failures.Where(pair => now - pair.Value.Started >= Window).Select(pair => pair.Key).ToList())
            {
                _failures.Remove(expired);
            }
            if (!_failures.TryGetValue(client, out var entry)) _failures[client] = entry = (now, []);
            if (entry.Tokens.Count < Limit) entry.Tokens.Add(hash);
        }
    }
}
