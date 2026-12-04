namespace Foreman.Api.Auth;

public static class ReturnUrl
{
    /// <summary>
    /// Where to send the browser after sign-in: only a path on our own origin.
    /// Anything else ("//evil.example", "/\evil.example", "https://…", control
    /// characters, an API path) becomes "/", so a crafted login link can never
    /// bounce a user to another site.
    /// </summary>
    public static string Sanitize(string? raw)
    {
        if (string.IsNullOrEmpty(raw) || raw.Length > 2048 || raw[0] != '/') return "/";
        if (raw.Length > 1 && raw[1] == '/') return "/";
        foreach (var c in raw)
        {
            if (c == '\\' || char.IsControl(c)) return "/";
        }
        if (raw.Equals("/api", StringComparison.OrdinalIgnoreCase) ||
            raw.StartsWith("/api/", StringComparison.OrdinalIgnoreCase) ||
            raw.StartsWith("/api?", StringComparison.OrdinalIgnoreCase)) return "/";
        return raw;
    }
}
