using System.Security.Cryptography;
using System.Text;

namespace Homebase.Host.Auth;

/// <summary>
/// Sign-in settings. Locally they come from user secrets (<c>Auth:*</c>), in the cloud from SSM.
/// <list type="bullet">
/// <item><c>Auth:PublicBaseUrl</c>: the address people sign in through (localhost, or the Tailscale name). Redirect
/// URIs are built from it, never from the request's Host header.</item>
/// <item><c>Auth:JwtSecret</c>: at least 32 bytes. Locally, if it isn't set, one is made and kept in the data folder.</item>
/// <item><c>Auth:Google:Authority</c> (Development only): an OpenID provider standing in for Google, such as the
/// <c>devauth</c> mock in docker-compose. The host reads its discovery document, token endpoint and keys from this
/// address; <c>Auth:Google:PublicAuthority</c> is where browsers are sent to sign in (the tailnet name), and
/// defaults to the same address.</item>
/// <item><c>Auth:Google:ClientId</c>/<c>ClientSecret</c>; <c>Auth:Apple:ServicesId</c>/<c>TeamId</c>/<c>KeyId</c>/<c>PrivateKeyPath</c> (the .p8).</item>
/// </list>
/// </summary>
public sealed class AuthOptions
{
    public const string Issuer = "homebase";
    public const string Audience = "homebase";

    public required string PublicBaseUrl { get; init; }
    public required byte[] JwtKey { get; init; }
    public TimeSpan AccessTokenLifetime { get; init; } = TimeSpan.FromMinutes(15);
    /// <summary>Rolling: every refresh issues a new token with a fresh lifetime, so an app used weekly stays signed in.</summary>
    public TimeSpan RefreshTokenLifetime { get; init; } = TimeSpan.FromDays(60);
    public TimeSpan InviteLifetime { get; init; } = TimeSpan.FromDays(7);

    public string? GoogleClientId { get; init; }
    public string? GoogleClientSecret { get; init; }
    /// <summary>A stand-in for Google in development (null: the real Google). Also the issuer its tokens carry.</summary>
    public string? GoogleAuthority { get; init; }
    public string? GooglePublicAuthority { get; init; }
    public string? AppleServicesId { get; init; }
    public string? AppleTeamId { get; init; }
    public string? AppleKeyId { get; init; }
    public string? ApplePrivateKeyPath { get; init; }

    public bool GoogleConfigured => !string.IsNullOrWhiteSpace(GoogleClientId) && !string.IsNullOrWhiteSpace(GoogleClientSecret);
    public bool AppleConfigured => !string.IsNullOrWhiteSpace(AppleServicesId) && !string.IsNullOrWhiteSpace(AppleTeamId)
        && !string.IsNullOrWhiteSpace(AppleKeyId) && !string.IsNullOrWhiteSpace(ApplePrivateKeyPath);

    public string RedirectUri(string provider) => $"{PublicBaseUrl.TrimEnd('/')}/api/auth/{provider}/callback";

    public static AuthOptions From(IConfiguration config, AppOptions app) => new()
    {
        PublicBaseUrl = config["Auth:PublicBaseUrl"] ?? $"http://localhost:{app.Port}",
        JwtKey = JwtKeyFrom(config["Auth:JwtSecret"], app.DataDirectory),
        GoogleClientId = config["Auth:Google:ClientId"],
        GoogleClientSecret = config["Auth:Google:ClientSecret"],
        GoogleAuthority = MockAuthority(config, "Auth:Google:Authority"),
        GooglePublicAuthority = MockAuthority(config, "Auth:Google:PublicAuthority") ?? MockAuthority(config, "Auth:Google:Authority"),
        AppleServicesId = config["Auth:Apple:ServicesId"],
        AppleTeamId = config["Auth:Apple:TeamId"],
        AppleKeyId = config["Auth:Apple:KeyId"],
        ApplePrivateKeyPath = config["Auth:Apple:PrivateKeyPath"],
    };

    /// <summary>A stand-in provider is refused outside Development, so a stray setting can't let a mock sign people in.</summary>
    private static string? MockAuthority(IConfiguration config, string key)
    {
        if (config[key] is not { Length: > 0 } value) return null;
        if (!string.Equals(config[HostDefaults.EnvironmentKey], Environments.Development, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException($"{key} is only allowed in Development.");
        return value.TrimEnd('/');
    }

    private static byte[] JwtKeyFrom(string? configured, string dataDirectory)
    {
        if (!string.IsNullOrEmpty(configured))
        {
            var bytes = Encoding.UTF8.GetBytes(configured);
            if (bytes.Length < 32) throw new InvalidOperationException("Auth:JwtSecret must be at least 32 bytes.");
            return bytes;
        }
        // Local mode: keep one across restarts so sign-ins survive them.
        Directory.CreateDirectory(dataDirectory);
        var path = Path.Combine(dataDirectory, "jwt-secret.txt");
        if (File.Exists(path))
        {
            var existing = Convert.FromBase64String(File.ReadAllText(path).Trim());
            if (existing.Length >= 32) return existing;
        }
        var key = RandomNumberGenerator.GetBytes(48);
        File.WriteAllText(path, Convert.ToBase64String(key));
        return key;
    }
}
