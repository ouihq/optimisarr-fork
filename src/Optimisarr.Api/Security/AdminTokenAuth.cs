using System.Security.Cryptography;
using System.Text;

namespace Optimisarr.Api.Security;

public static class AdminTokenAuth
{
    public const string EnvironmentVariable = "OPTIMISARR_ADMIN_TOKEN";
    public const string SessionCookie = "optimisarr_admin_session";

    public static bool Required(string? configuredToken) => !string.IsNullOrWhiteSpace(configuredToken);

    public static bool IsOpenPath(PathString path) =>
        path.Equals("/api/health", StringComparison.OrdinalIgnoreCase)
        || path.Equals("/api/ready", StringComparison.OrdinalIgnoreCase)
        || path.Equals("/api/auth/status", StringComparison.OrdinalIgnoreCase)
        // A sidecar pairing for the first time holds only the PIN the operator read off this
        // server — it has no admin token and cannot obtain one, so this route carries its own
        // authentication instead. The PIN is the credential here: the route is inert unless an
        // operator has just issued one, it dies after five wrong guesses, and it expires in
        // minutes. It hands out nothing without the correct code.
        || path.Equals("/api/workers/pair", StringComparison.OrdinalIgnoreCase)
        // Likewise for a paired sidecar checking in. It authenticates with its own 32-byte
        // credential, which is a stronger secret than the admin token and authorises only the
        // worker routes; a revoked worker fails here because its stored fingerprint is gone.
        || path.Equals("/api/workers/heartbeat", StringComparison.OrdinalIgnoreCase)
        || path.Equals("/api/workers/log", StringComparison.OrdinalIgnoreCase)
        // Claiming work and managing a claim are likewise worker-credential routes. The lease ones
        // carry an id, so they are matched by segment rather than exact equality — and deliberately
        // scoped to /leases so this cannot widen to the whole /api/workers surface by accident.
        || path.Equals("/api/workers/claim", StringComparison.OrdinalIgnoreCase)
        || path.StartsWithSegments("/api/workers/leases", StringComparison.OrdinalIgnoreCase)
        // A Sonarr/Radarr webhook cannot carry the admin token either. It presents its connection's own
        // 32-byte password, checked by the route before it reads anything; a connection without one
        // accepts nothing, and the route can only take in files that already sit inside a library.
        || ArrWebhookAuth.IsWebhookPath(path);

    public static bool IsProtectedPath(PathString path) =>
        path.StartsWithSegments("/api", StringComparison.OrdinalIgnoreCase)
        || path.StartsWithSegments("/hubs", StringComparison.OrdinalIgnoreCase);

    public static bool IsAuthorized(HttpRequest request, string configuredToken, AdminSessions sessions) =>
        SuppliedToken(request) is { } supplied
            ? FixedTimeEquals(supplied, configuredToken)
            : PresentedSessions(request, sessions).Any(cookie => sessions.IsValid(cookie.Id));

    /// <summary>
    /// This install's session cookies on the request. Both names are read, because behind a proxy the
    /// scheme seen here can differ between a page and its WebSocket.
    /// </summary>
    public static IEnumerable<(bool Secure, string Name, string Id)> PresentedSessions(HttpRequest request, AdminSessions sessions)
    {
        foreach (var secure in new[] { false, true })
        {
            var name = sessions.CookieName(secure);
            if (request.Cookies.TryGetValue(name, out var id)) yield return (secure, name, id);
        }
    }

    /// <summary>The admin token this request presents itself, as opposed to relying on a cookie.</summary>
    public static string? SuppliedToken(HttpRequest request) =>
        TokenFromAuthorizationHeader(request) ?? TokenFromHubQueryString(request);

    /// <summary>
    /// Whether a cookie-authenticated request may act. A browser names the page that sent it; other
    /// sites on the same host count as same-site, so SameSite cookies alone do not stop them.
    /// </summary>
    public static bool IsAllowedOrigin(HttpRequest request)
    {
        var method = request.Method;
        if ((HttpMethods.IsGet(method) || HttpMethods.IsHead(method) || HttpMethods.IsOptions(method))
            && !request.Path.StartsWithSegments("/hubs", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        // Set by the browser itself and unaffected by proxies, but only sent over HTTPS or localhost.
        var fetchSite = request.Headers["Sec-Fetch-Site"].ToString();
        if (fetchSite.Length > 0)
        {
            return fetchSite is "same-origin" or "none";
        }

        var origin = request.Headers.Origin.ToString();
        if (origin.Length == 0)
        {
            return true;
        }

        // A cross-site page cannot set X-Forwarded-Host without a preflight, which is never granted.
        var forwardedHost = First("X-Forwarded-Host");
        if (forwardedHost.Length > 0 && new HostString(forwardedHost).Port is null
            && int.TryParse(First("X-Forwarded-Port"), out var forwardedPort))
        {
            forwardedHost = $"{forwardedHost}:{forwardedPort}";
        }

        return Uri.TryCreate(origin, UriKind.Absolute, out var page)
            && (Matches(page, request.Host.Value) || Matches(page, forwardedHost));

        string First(string header) => request.Headers[header].ToString().Split(',', 2)[0].Trim();

        static bool Matches(Uri page, string? host) =>
            !string.IsNullOrEmpty(host)
            && Uri.TryCreate($"{page.Scheme}://{host}", UriKind.Absolute, out var server)
            && server.Port == page.Port
            && server.Host.Equals(page.Host, StringComparison.OrdinalIgnoreCase);
    }

    public static void SetSessionCookie(HttpResponse response, AdminSessions sessions, string sessionId, bool secure)
    {
        var options = CookieOptions(secure);
        options.MaxAge = AdminSessions.Lifetime;
        response.Cookies.Append(sessions.CookieName(secure), sessionId, options);
    }

    public static void ClearSessionCookie(HttpResponse response, string name, bool secure) =>
        response.Cookies.Delete(name, CookieOptions(secure));

    public static bool IsSecure(HttpRequest request) =>
        request.IsHttps
        || string.Equals(
            request.Headers["X-Forwarded-Proto"].ToString().Split(',', 2)[0].Trim(),
            "https",
            StringComparison.OrdinalIgnoreCase);

    private static CookieOptions CookieOptions(bool secure) =>
        new() { HttpOnly = true, Secure = secure, SameSite = SameSiteMode.Strict, Path = "/" };

    private static string? TokenFromAuthorizationHeader(HttpRequest request)
    {
        var header = request.Headers.Authorization.ToString();
        const string prefix = "Bearer ";
        return header.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)
            ? header[prefix.Length..].Trim()
            : null;
    }

    private static string? TokenFromHubQueryString(HttpRequest request)
    {
        if (request.Path.StartsWithSegments("/hubs", StringComparison.OrdinalIgnoreCase)
            && request.Query.TryGetValue("access_token", out var token)
            && !string.IsNullOrWhiteSpace(token))
        {
            return token.ToString();
        }

        return null;
    }

    private static bool FixedTimeEquals(string supplied, string expected)
    {
        var suppliedHash = SHA256.HashData(Encoding.UTF8.GetBytes(supplied));
        var expectedHash = SHA256.HashData(Encoding.UTF8.GetBytes(expected));
        return CryptographicOperations.FixedTimeEquals(suppliedHash, expectedHash);
    }
}
