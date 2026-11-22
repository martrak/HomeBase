using System.Net;
using System.Security.Cryptography;
using Homebase.Data.Entities;
using Homebase.Host.Auth;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;

namespace Homebase.Host.Tests;

/// <summary>Provider ID-token checks, our access tokens and the dev sign-in rule. No database or network.</summary>
public sealed class AuthTests
{
    private static readonly RsaSecurityKey ProviderKey = new(RSA.Create(2048)) { KeyId = "test-key" };
    private static readonly RsaSecurityKey OtherKey = new(RSA.Create(2048)) { KeyId = "test-key" };

    private sealed class FakeKeys : IProviderKeys
    {
        public Task<ICollection<SecurityKey>> GetAsync(string provider, CancellationToken ct) => Task.FromResult<ICollection<SecurityKey>>([ProviderKey]);
    }

    private static readonly AuthOptions Options = new()
    {
        PublicBaseUrl = "http://localhost:5290",
        JwtKey = RandomNumberGenerator.GetBytes(48),
        GoogleClientId = "google-client",
        GoogleClientSecret = "secret",
        AppleServicesId = "com.example.playbook.dev",
    };

    private static IdTokenValidator Validator => new(new FakeKeys(), Options);

    private static string IdToken(string issuer = "https://accounts.google.com", string audience = "google-client", string nonce = "n-1",
        DateTime? expires = null, SecurityKey? key = null, object? emailVerified = null, string sub = "google-sub-1", string email = "Pat@Example.com")
    {
        var claims = new Dictionary<string, object> { ["sub"] = sub, ["nonce"] = nonce, ["email"] = email, ["email_verified"] = emailVerified ?? true, ["name"] = "Pat Smith", ["given_name"] = "Pat", ["family_name"] = "Smith" };
        var exp = expires ?? DateTime.UtcNow.AddMinutes(5);
        return new JsonWebTokenHandler().CreateToken(new SecurityTokenDescriptor
        {
            Issuer = issuer,
            Audience = audience,
            IssuedAt = exp.AddMinutes(-10),
            NotBefore = exp.AddMinutes(-10),
            Expires = exp,
            Claims = claims,
            SigningCredentials = new SigningCredentials(key ?? ProviderKey, SecurityAlgorithms.RsaSha256),
        });
    }

    [Fact]
    public async Task A_good_Google_token_gives_the_subject_and_a_normalised_verified_email()
    {
        var id = await Validator.ValidateAsync(Providers.Google, IdToken(), "n-1", null, default);
        Assert.Equal(new ExternalIdentity("google", "google-sub-1", "pat@example.com", true, "Pat Smith", "Pat", "Smith"), id);
    }

    [Fact]
    public async Task Apple_sends_email_verified_as_a_string_and_the_name_outside_the_token()
    {
        var token = IdToken(issuer: "https://appleid.apple.com", audience: "com.example.playbook.dev", emailVerified: "true", sub: "apple-sub");
        var id = await Validator.ValidateAsync(Providers.Apple, token, "n-1", new AppleUserName("Pat", "Smith"), default);
        Assert.True(id.EmailVerified);
        Assert.Equal(("Pat Smith", "Pat", "Smith"), (id.Name, id.GivenName, id.FamilyName));
    }

    public static TheoryData<string, string> BadTokens => new()
    {
        { "wrong audience", IdToken(audience: "someone-else") },
        { "wrong issuer", IdToken(issuer: "https://evil.example.com") },
        { "expired", IdToken(expires: DateTime.UtcNow.AddMinutes(-10)) },
        { "bad nonce", IdToken(nonce: "replayed") },
        { "wrong key", IdToken(key: OtherKey) },
    };

    [Theory]
    [MemberData(nameof(BadTokens))]
    public async Task Bad_tokens_are_refused(string why, string token)
    {
        _ = why;
        await Assert.ThrowsAsync<SignInFailedException>(() => Validator.ValidateAsync(Providers.Google, token, "n-1", null, default));
    }

    [Theory]
    [InlineData("sam@getfamilyplaybook.com", true)]
    [InlineData("Sam.Two@GetFamilyPlaybook.com", true)]
    [InlineData("owner@gmail.com", false)]
    [InlineData("sam@getfamilyplaybook.com.evil.example", false)]
    [InlineData("sam@evil.getfamilyplaybook.com", false)]
    [InlineData("@getfamilyplaybook.com", false)]
    public async Task The_development_stand_in_for_Google_only_takes_getfamilyplaybook_addresses(string email, bool allowed)
    {
        const string mock = "http://127.0.0.1:8080/google";
        var options = new AuthOptions { PublicBaseUrl = Options.PublicBaseUrl, JwtKey = Options.JwtKey, GoogleClientId = "google-client", GoogleClientSecret = "x", GoogleAuthority = mock };
        var validator = new IdTokenValidator(new FakeKeys(), options);
        var token = IdToken(issuer: mock, email: email);
        if (allowed) Assert.Equal(email.ToLowerInvariant(), (await validator.ValidateAsync(Providers.Google, token, "n-1", null, default)).Email);
        else Assert.Equal("mock_domain", (await Assert.ThrowsAsync<SignInFailedException>(() => validator.ValidateAsync(Providers.Google, token, "n-1", null, default))).Code);
    }

    [Fact]
    public async Task Real_Google_takes_any_address()
    {
        var id = await Validator.ValidateAsync(Providers.Google, IdToken(email: "owner@gmail.com"), "n-1", null, default);
        Assert.Equal("owner@gmail.com", id.Email);
    }

    [Fact]
    public async Task An_unverified_email_is_kept_but_never_counts_as_verified()
    {
        var id = await Validator.ValidateAsync(Providers.Google, IdToken(emailVerified: false), "n-1", null, default);
        Assert.False(id.EmailVerified);
    }

    [Fact]
    public async Task Access_tokens_carry_the_user_household_and_role_and_check_out()
    {
        var (token, expires) = new AccessTokens(Options, TimeProvider.System).Create(7, 3, HouseholdRole.Owner);
        Assert.True(expires > DateTime.UtcNow.AddMinutes(14));
        var result = await new JsonWebTokenHandler().ValidateTokenAsync(token, AccessTokens.Validation(Options));
        Assert.True(result.IsValid);
        var principal = new System.Security.Claims.ClaimsPrincipal(result.ClaimsIdentity);
        Assert.Equal(7, AccessTokens.UserId(principal));
        Assert.Equal(3, AccessTokens.HouseholdId(principal));
        Assert.Equal("owner", principal.FindFirst(AccessTokens.RoleClaim)!.Value);

        var otherKey = new AuthOptions { PublicBaseUrl = "x", JwtKey = RandomNumberGenerator.GetBytes(48) };
        Assert.False((await new JsonWebTokenHandler().ValidateTokenAsync(token, AccessTokens.Validation(otherKey))).IsValid);
    }

    private sealed class Env(string name) : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = name;
        public string ApplicationName { get; set; } = "test";
        public string ContentRootPath { get; set; } = ".";
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
    }

    private static HttpContext Request(IPAddress ip, string? forwardedFor = null)
    {
        var ctx = new DefaultHttpContext();
        ctx.Connection.RemoteIpAddress = ip;
        if (forwardedFor is not null) ctx.Request.Headers["X-Forwarded-For"] = forwardedFor;
        return ctx;
    }

    [Fact]
    public void Dev_sign_in_is_only_for_Development_on_this_PC_and_not_through_tailscale()
    {
        Assert.True(AuthEndpoints.DevSignInAllowed(new Env("Development"), Request(IPAddress.Loopback)));
        Assert.True(AuthEndpoints.DevSignInAllowed(new Env("Development"), Request(IPAddress.IPv6Loopback)));
        Assert.False(AuthEndpoints.DevSignInAllowed(new Env("Production"), Request(IPAddress.Loopback)));
        Assert.False(AuthEndpoints.DevSignInAllowed(new Env("Development"), Request(IPAddress.Parse("100.64.0.7"))));
        // tailscale serve connects from loopback but says who it's forwarding for.
        Assert.False(AuthEndpoints.DevSignInAllowed(new Env("Development"), Request(IPAddress.Loopback, "100.64.0.7")));
    }

    [Fact]
    public void A_bad_browser_time_zone_becomes_UTC()
    {
        Assert.Equal("America/New_York", Accounts.ValidZone("America/New_York"));
        Assert.Equal("UTC", Accounts.ValidZone("Mars/Olympus_Mons"));
        Assert.Equal("UTC", Accounts.ValidZone(null));
    }
}
