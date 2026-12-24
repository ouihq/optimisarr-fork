namespace Optimisarr.Api.Security;

/// <summary>A saved secret belongs to the server it was entered for: same scheme, host and port.</summary>
public static class SecretScope
{
    public const string ErrorCode = "connection.secretRequired";
    public const string Error = "The address changed. Enter the API key or token again so the saved one is not sent to a new server.";

    public static bool SameServer(string? savedUrl, string? newUrl) =>
        Uri.TryCreate(savedUrl?.Trim(), UriKind.Absolute, out var saved)
        && Uri.TryCreate(newUrl?.Trim(), UriKind.Absolute, out var next)
            ? saved.Scheme == next.Scheme && saved.Port == next.Port
                && saved.Host.Equals(next.Host, StringComparison.OrdinalIgnoreCase)
            : string.Equals(savedUrl?.Trim(), newUrl?.Trim(), StringComparison.Ordinal);

    /// <summary>Whether keeping <paramref name="savedSecret"/> would hand it to a different server.</summary>
    public static bool WouldLeak(string? savedSecret, string? newSecret, string? savedUrl, string? newUrl) =>
        newSecret is null && !string.IsNullOrEmpty(savedSecret) && !SameServer(savedUrl, newUrl);
}
