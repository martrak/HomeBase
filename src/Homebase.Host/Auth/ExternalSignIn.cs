using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Homebase.Core;
using Homebase.Host.Web;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Protocols;
using Microsoft.IdentityModel.Protocols.OpenIdConnect;
using Microsoft.IdentityModel.Tokens;

namespace Homebase.Host.Auth;

/// <summary>Who Google or Apple says signed in, from a checked ID token.</summary>
public sealed record ExternalIdentity(string Provider, string Subject, string? Email, bool EmailVerified, string? Name,
    string? GivenName = null, string? FamilyName = null);

/// <summary>The name Apple posts beside the token, on the first sign-in only.</summary>
public sealed record AppleUserName(string? FirstName, string? LastName)
{
    public string? Full => $"{FirstName} {LastName}".Trim() is { Length: > 0 } s ? s : null;
}

/// <summary>A provider's published signing keys. A seam so tests can sign their own ID tokens.</summary>
public interface IProviderKeys
{
    Task<ICollection<SecurityKey>> GetAsync(string provider, CancellationToken ct);
}

/// <summary>Google's and Apple's keys from their discovery documents, cached in static fields so a warm Lambda
/// (or the local host) keeps them between requests; they refresh on their own schedule.</summary>
public sealed class ProviderKeys(AuthOptions options) : IProviderKeys
{
    private static readonly Dictionary<string, ConfigurationManager<OpenIdConnectConfiguration>> Managers = new()
    {
        [Providers.Google] = Manager("https://accounts.google.com/.well-known/openid-configuration"),
        [Providers.Apple] = Manager("https://appleid.apple.com/.well-known/openid-configuration"),
    };

    // A development stand-in for Google (AuthOptions.GoogleAuthority), usually on plain http on this PC.
    private readonly ConfigurationManager<OpenIdConnectConfiguration>? mockGoogle = options.GoogleAuthority is { } a
        ? new(a + "/.well-known/openid-configuration", new OpenIdConnectConfigurationRetriever(), new HttpDocumentRetriever { RequireHttps = false })
        : null;

    private static ConfigurationManager<OpenIdConnectConfiguration> Manager(string url) =>
        new(url, new OpenIdConnectConfigurationRetriever(), new HttpDocumentRetriever { RequireHttps = true });

    public async Task<ICollection<SecurityKey>> GetAsync(string provider, CancellationToken ct) =>
        (await (provider == Providers.Google && mockGoogle is not null ? mockGoogle : Managers[provider]).GetConfigurationAsync(ct)).SigningKeys;
}

public static class Providers
{
    public const string Google = "google";
    public const string Apple = "apple";
    public static bool IsKnown(string p) => p is Google or Apple;
}

/// <summary>
/// Checks a provider's ID token: the signature against its published keys, <c>iss</c>, <c>aud</c>, <c>exp</c> and the
/// <c>nonce</c> this sign-in started with. Users are identified by <c>sub</c>; email is only for linking.
/// </summary>
public sealed class IdTokenValidator(IProviderKeys keys, AuthOptions options)
{
    private static readonly Dictionary<string, string[]> Issuers = new()
    {
        [Providers.Google] = ["https://accounts.google.com", "accounts.google.com"],
        [Providers.Apple] = ["https://appleid.apple.com"],
    };

    public async Task<ExternalIdentity> ValidateAsync(string provider, string idToken, string nonce, AppleUserName? appleName, CancellationToken ct)
    {
        var audience = provider == Providers.Google ? options.GoogleClientId : options.AppleServicesId;
        var result = await new JsonWebTokenHandler().ValidateTokenAsync(idToken, new TokenValidationParameters
        {
            ValidIssuers = provider == Providers.Google && options.GoogleAuthority is { } mock ? [mock] : Issuers[provider],
            ValidAudience = audience,
            IssuerSigningKeys = await keys.GetAsync(provider, ct),
            ValidAlgorithms = [SecurityAlgorithms.RsaSha256],
            ClockSkew = TimeSpan.FromMinutes(2),
        });
        if (!result.IsValid) throw new SignInFailedException("check", "The sign-in couldn't be checked. Try again.", result.Exception);
        var claims = result.Claims;
        object? Claim(string name) => claims.TryGetValue(name, out var v) ? v : null;
        if (Claim("nonce") is not string got || !Secrets.Equal(got, nonce))
            throw new SignInFailedException("check", "The sign-in couldn't be checked. Try again.");
        var sub = Claim("sub") as string;
        if (string.IsNullOrEmpty(sub)) throw new SignInFailedException("identity", "The sign-in didn't say who you are.");
        var email = (Claim("email") as string)?.Trim().ToLowerInvariant();
        // Google sends a boolean; Apple sends "true" as a string.
        var verified = Claim("email_verified") switch { bool b => b, string s => s == "true", _ => false };
        var google = provider == Providers.Google;
        // The development stand-in signs anyone in as any email it's given, so it only takes made-up addresses:
        // never a real person's, which could link to their account.
        if (google && options.GoogleAuthority is not null && !IsMockAddress(email))
            throw new SignInFailedException("mock_domain", $"The stand-in sign-in only takes {MockDomain} addresses.");
        var name = google ? Claim("name") as string : appleName?.Full;
        // Google's profile scope puts the parts in the token (given_name, family_name); Apple posts them beside it.
        var given = google ? Claim("given_name") as string : appleName?.FirstName;
        var family = google ? Claim("family_name") as string : appleName?.LastName;
        return new ExternalIdentity(provider, sub, email, verified && email is not null, Clean(name), Clean(given), Clean(family));
    }

    private static string? Clean(string? s) => string.IsNullOrWhiteSpace(s) ? null : s.Trim();

    /// <summary>The only addresses the development stand-in for Google accepts.</summary>
    public const string MockDomain = "@getfamilyplaybook.com";

    public static bool IsMockAddress(string? email) =>
        email is not null && email.Length > MockDomain.Length && email.EndsWith(MockDomain, StringComparison.Ordinal) && email.IndexOf('@') == email.Length - MockDomain.Length;
}

/// <summary>A sign-in that didn't work. <see cref="Code"/> is what the page is sent back with (<c>?signin_error=</c>):
/// one of a fixed set it has its own words for, never free text.</summary>
public sealed class SignInFailedException(string code, string message, Exception? inner = null) : Exception(message, inner)
{
    public string Code { get; } = code;
}

/// <summary>What a sign-in in progress carries through the provider's redirect, in an encrypted cookie.</summary>
/// <c>Signup</c> is the sign-up code, if one was typed: needed only to start a new household.
public sealed record SignInState(string Provider, string State, string Nonce, string? Verifier, string? TimeZone, string? Invite, DateTime ExpiresAtUtc, string? Signup = null);

/// <summary>
/// The redirect sign-in with Google and Apple. Start sets a short-lived encrypted cookie with the state, nonce and
/// (for Google) the PKCE verifier, then sends the browser to the provider. The provider sends the browser back to
/// the callback, which checks the state, swaps the code for an ID token (an outbound call) and checks it. The
/// provider never has to reach this host, so it works on localhost and on the tailnet.
/// </summary>
public sealed class ExternalSignIn(AuthOptions options, IHttpClientFactory http, IdTokenValidator validator, IDataProtectionProvider protection, TimeProvider clock)
{
    public const string StateCookie = "hb_signin";
    private static readonly TimeSpan StateLifetime = TimeSpan.FromMinutes(10);
    private IDataProtector Protector => protection.CreateProtector("Homebase.SignInState");

    public bool Configured(string provider) => provider switch
    {
        Providers.Google => options.GoogleConfigured,
        Providers.Apple => options.AppleConfigured,
        _ => false,
    };

    /// <summary>The provider's sign-in page to send the browser to, with the state cookie set.</summary>
    public string Start(HttpContext ctx, string provider, string? timeZone, string? invite, string? signup = null)
    {
        if (!Configured(provider)) throw new ApiException(404, $"Sign-in with {provider} isn't set up on this server.");
        var state = new SignInState(provider, Secrets.NewToken(), Secrets.NewToken(),
            provider == Providers.Google ? Secrets.NewToken() : null, timeZone, invite, clock.GetUtcNow().UtcDateTime + StateLifetime, signup);
        var https = RefreshTokens.IsHttps(ctx);
        ctx.Response.Cookies.Append(StateCookie, Protector.Protect(JsonSerializer.Serialize(state)), new CookieOptions
        {
            HttpOnly = true,
            Path = "/api/auth",
            MaxAge = StateLifetime,
            // Apple returns with a cross-site form POST, which only carries SameSite=None cookies (and those must be
            // Secure). Plain http is only ever localhost with Google, whose return is a top-level GET: Lax works.
            Secure = https,
            SameSite = https ? SameSiteMode.None : SameSiteMode.Lax,
        });

        var query = new Dictionary<string, string?>
        {
            ["response_type"] = "code",
            ["redirect_uri"] = options.RedirectUri(provider),
            ["state"] = state.State,
            ["nonce"] = state.Nonce,
        };
        if (provider == Providers.Google)
        {
            query["client_id"] = options.GoogleClientId;
            query["scope"] = "openid email profile";
            query["code_challenge"] = Base64UrlEncoder.Encode(SHA256.HashData(Encoding.ASCII.GetBytes(state.Verifier!)));
            query["code_challenge_method"] = "S256";
            query["prompt"] = "select_account";
            return Microsoft.AspNetCore.WebUtilities.QueryHelpers.AddQueryString(
                options.GooglePublicAuthority is { } mock ? mock + "/authorize" : "https://accounts.google.com/o/oauth2/v2/auth", query);
        }
        query["client_id"] = options.AppleServicesId;
        query["scope"] = "name email";
        query["response_mode"] = "form_post";
        return Microsoft.AspNetCore.WebUtilities.QueryHelpers.AddQueryString("https://appleid.apple.com/auth/authorize", query);
    }

    /// <summary>Finishes a sign-in at the callback: checks the state, exchanges the code, checks the ID token.</summary>
    public async Task<(ExternalIdentity Identity, SignInState State)> CompleteAsync(HttpContext ctx, string provider, string? code, string? returnedState, string? appleUser, CancellationToken ct)
    {
        var state = ReadState(ctx);
        ctx.Response.Cookies.Delete(StateCookie, new CookieOptions { Path = "/api/auth" });
        if (state is null || state.Provider != provider || state.ExpiresAtUtc < clock.GetUtcNow().UtcDateTime
            || returnedState is null || !Secrets.Equal(state.State, returnedState))
            throw new SignInFailedException("expired", "The sign-in took too long or was started elsewhere. Try again.");
        if (string.IsNullOrEmpty(code)) throw new SignInFailedException("cancelled", "The sign-in was cancelled.");

        var idToken = await ExchangeAsync(provider, code, state, ct);
        var identity = await validator.ValidateAsync(provider, idToken, state.Nonce, AppleName(appleUser), ct);
        return (identity, state);
    }

    private SignInState? ReadState(HttpContext ctx)
    {
        var cookie = ctx.Request.Cookies[StateCookie];
        if (string.IsNullOrEmpty(cookie)) return null;
        try { return JsonSerializer.Deserialize<SignInState>(Protector.Unprotect(cookie)); }
        catch (Exception ex) when (ex is CryptographicException or JsonException) { return null; }
    }

    private async Task<string> ExchangeAsync(string provider, string code, SignInState state, CancellationToken ct)
    {
        var form = new Dictionary<string, string>
        {
            ["grant_type"] = "authorization_code",
            ["code"] = code,
            ["redirect_uri"] = options.RedirectUri(provider),
        };
        string url;
        if (provider == Providers.Google)
        {
            url = options.GoogleAuthority is { } mock ? mock + "/token" : "https://oauth2.googleapis.com/token";
            form["client_id"] = options.GoogleClientId!;
            form["client_secret"] = options.GoogleClientSecret!;
            form["code_verifier"] = state.Verifier!;
        }
        else
        {
            url = "https://appleid.apple.com/auth/token";
            form["client_id"] = options.AppleServicesId!;
            form["client_secret"] = AppleClientSecret();
        }
        using var response = await http.CreateClient("signin").PostAsync(url, new FormUrlEncodedContent(form), ct);
        if (!response.IsSuccessStatusCode) throw new SignInFailedException("provider", $"{(provider == Providers.Google ? "Google" : "Apple")} didn't accept the sign-in ({(int)response.StatusCode}). Try again.");
        var body = await response.Content.ReadFromJsonAsync<JsonObject>(ct);
        return body?["id_token"]?.GetValue<string>() ?? throw new SignInFailedException("provider", "The provider didn't return an ID token.");
    }

    /// <summary>Apple's client secret: an ES256 JWT signed with the .p8 key, made when needed (it may live at most six months).</summary>
    private string AppleClientSecret()
    {
        using var key = ECDsa.Create();
        key.ImportFromPem(options.ApplePrivateKey ?? File.ReadAllText(options.ApplePrivateKeyPath!));
        var now = clock.GetUtcNow().UtcDateTime;
        return new JsonWebTokenHandler().CreateToken(new SecurityTokenDescriptor
        {
            Issuer = options.AppleTeamId,
            Audience = "https://appleid.apple.com",
            IssuedAt = now,
            Expires = now.AddMinutes(5),
            Claims = new Dictionary<string, object> { ["sub"] = options.AppleServicesId! },
            SigningCredentials = new SigningCredentials(new ECDsaSecurityKey(key) { KeyId = options.AppleKeyId }, SecurityAlgorithms.EcdsaSha256),
        });
    }

    /// <summary>Apple sends the name only on the first sign-in, as a <c>user</c> form field outside the ID token.</summary>
    private static AppleUserName? AppleName(string? userJson)
    {
        if (string.IsNullOrEmpty(userJson)) return null;
        try
        {
            var name = JsonNode.Parse(userJson)?["name"];
            var parsed = new AppleUserName(name?["firstName"]?.GetValue<string>(), name?["lastName"]?.GetValue<string>());
            return parsed.Full is null ? null : parsed;
        }
        catch (JsonException) { return null; }
    }
}
