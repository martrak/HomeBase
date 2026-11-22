using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using Homebase.Data;
using Homebase.Data.Entities;
using Homebase.Host.Logging;
using Microsoft.EntityFrameworkCore;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;

namespace Homebase.Host.Auth;

/// <summary>The access token: an HS256 JWT with <c>sub</c>, <c>household_id</c> and <c>role</c>, valid 15 minutes,
/// kept only in the page's memory.</summary>
public sealed class AccessTokens(AuthOptions options, TimeProvider clock)
{
    public const string HouseholdClaim = "household_id";
    public const string RoleClaim = "role";
    /// <summary>The device's session, so the devices list can mark "this device" (the refresh cookie is only sent to /api/auth).</summary>
    public const string SessionClaim = "sid";

    public (string Token, DateTime ExpiresAtUtc) Create(long userId, long householdId, HouseholdRole role, Guid? session = null)
    {
        var now = clock.GetUtcNow().UtcDateTime;
        var expires = now + options.AccessTokenLifetime;
        var token = new JsonWebTokenHandler().CreateToken(new SecurityTokenDescriptor
        {
            Issuer = AuthOptions.Issuer,
            Audience = AuthOptions.Audience,
            IssuedAt = now,
            NotBefore = now,
            Expires = expires,
            Claims = new Dictionary<string, object>
            {
                [JwtRegisteredClaimNames.Sub] = userId.ToString(),
                [JwtRegisteredClaimNames.Jti] = Guid.NewGuid().ToString("N"),
                [HouseholdClaim] = householdId.ToString(),
                [RoleClaim] = role.ToString().ToLowerInvariant(),
                [SessionClaim] = (session ?? Guid.Empty).ToString("N"),
            },
            SigningCredentials = new SigningCredentials(new SymmetricSecurityKey(options.JwtKey), SecurityAlgorithms.HmacSha256),
        });
        return (token, expires);
    }

    public static TokenValidationParameters Validation(AuthOptions options) => new()
    {
        ValidIssuer = AuthOptions.Issuer,
        ValidAudience = AuthOptions.Audience,
        IssuerSigningKey = new SymmetricSecurityKey(options.JwtKey),
        ValidAlgorithms = [SecurityAlgorithms.HmacSha256],
        ClockSkew = TimeSpan.FromSeconds(30),
        NameClaimType = JwtRegisteredClaimNames.Sub,
    };

    public static long? UserId(ClaimsPrincipal p) => long.TryParse(p.FindFirst(JwtRegisteredClaimNames.Sub)?.Value, out var v) ? v : null;
    public static long? HouseholdId(ClaimsPrincipal p) => long.TryParse(p.FindFirst(HouseholdClaim)?.Value, out var v) ? v : null;
    public static Guid? SessionId(ClaimsPrincipal? p) => Guid.TryParse(p?.FindFirst(SessionClaim)?.Value, out var v) && v != Guid.Empty ? v : null;
}

/// <summary>Random tokens and their stored form.</summary>
public static class Secrets
{
    public static string NewToken() => Base64UrlEncoder.Encode(RandomNumberGenerator.GetBytes(32));
    public static string Hash(string raw) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(raw))).ToLowerInvariant();
    public static bool Equal(string a, string b) => CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(a), Encoding.UTF8.GetBytes(b));
}

/// <summary>
/// Invite codes: ten characters from Crockford's base32 (no I, L, O or U), shown as <c>K7QM4-XPA2B</c>, short
/// enough to read out or type. 50 bits, live for a week. The code is the invite's token, so the link, the QR code
/// and the typed code all look up the same row. Older invites have a long token, and still work.
/// </summary>
public static class InviteCodes
{
    private const string Alphabet = "0123456789ABCDEFGHJKMNPQRSTVWXYZ";
    public const int Length = 10;

    public static string New()
    {
        var chars = new char[Length];
        for (var i = 0; i < Length; i++) chars[i] = Alphabet[RandomNumberGenerator.GetInt32(Alphabet.Length)];
        return $"{new string(chars, 0, 5)}-{new string(chars, 5, 5)}";
    }

    /// <summary>What someone typed, as stored: upper case, no spaces or dashes, and the look-alikes read as digits
    /// (O as 0, I and L as 1). Null if it can't be a code.</summary>
    public static string? Normalize(string typed)
    {
        var s = new StringBuilder();
        foreach (var c in typed.ToUpperInvariant())
        {
            if (c is ' ' or '-') continue;
            var d = c switch { 'O' => '0', 'I' or 'L' => '1', _ => c };
            if (!Alphabet.Contains(d)) return null;
            s.Append(d);
        }
        return s.Length == Length ? s.ToString() : null;
    }

    /// <summary>The hashes an invite token or typed code could be stored under: as given (older long tokens), and as a code.</summary>
    public static string[] Hashes(string raw) =>
        Normalize(raw) is { } code ? [Secrets.Hash(raw.Trim()), Secrets.Hash(code)] : [Secrets.Hash(raw.Trim())];
}

/// <summary>Another request swapped this refresh token a moment ago: ask again (the browser now holds the new cookie).</summary>
public sealed class RefreshRaceException() : Exception("The refresh token was swapped by another request a moment ago.");

/// <summary>A signed-in device, for the devices list.</summary>
public sealed record SessionInfo(Guid Id, string? Device, DateTime SignedInAtUtc, DateTime LastUsedAtUtc, bool Current);

/// <summary>
/// Refresh tokens, ported from Contactify: stored hashed, rotated on every use, with reuse detection. The raw token
/// lives only in an HttpOnly cookie scoped to <c>/api/auth</c>.
/// </summary>
public sealed class RefreshTokens(HomebaseDbContext db, AuthOptions options, TimeProvider clock, ICallSiteLogger<RefreshTokens> log)
{
    public const string CookieName = "hb_refresh";

    private DateTime Now => clock.GetUtcNow().UtcDateTime;

    /// <summary>Starts a session on a device; returns the raw token for the cookie.</summary>
    public async Task<string> IssueAsync(long userId, string? userAgent, CancellationToken ct) =>
        (await AddAsync(userId, Guid.NewGuid(), userAgent, ct)).Raw;

    /// <summary>The session a raw token belongs to.</summary>
    public Task<Guid> SessionOfAsync(string raw, CancellationToken ct) =>
        db.RefreshTokens.Where(t => t.TokenHash == Secrets.Hash(raw)).Select(t => t.SessionId).SingleAsync(ct);

    private async Task<(RefreshToken Row, string Raw)> AddAsync(long userId, Guid session, string? userAgent, CancellationToken ct, string? raw = null)
    {
        raw ??= Secrets.NewToken();
        var row = new RefreshToken
        {
            UserId = userId,
            SessionId = session,
            TokenHash = Secrets.Hash(raw),
            ExpiresAtUtc = Now + options.RefreshTokenLifetime,
            UserAgent = userAgent is { Length: > 500 } ? userAgent[..500] : userAgent,
        };
        db.RefreshTokens.Add(row);
        await db.SaveChangesAsync(ct);
        return (row, raw);
    }

    /// <summary>How long after a token is swapped its old copy counts as another tab's request in the same moment, not a stolen copy.</summary>
    public static readonly TimeSpan RaceWindow = TimeSpan.FromSeconds(15);

    /// <summary>
    /// Swaps a refresh token for a new one in the same session. Null if it isn't valid. A token that was already
    /// rotated means a copy is in use somewhere: every session of the user is revoked. Unless it was rotated only
    /// moments ago (<see cref="RaceWindow"/>): that's two tabs refreshing at once, and the loser gets
    /// <see cref="RefreshRaceException"/> (no token, nothing revoked) and asks again with the cookie the winner set.
    /// The swap is one conditional statement, so only one request can win it.
    /// </summary>
    public async Task<(long UserId, Guid SessionId, string Raw)?> RotateAsync(string raw, string? userAgent, CancellationToken ct)
    {
        var token = await db.RefreshTokens.AsNoTracking().SingleOrDefaultAsync(t => t.TokenHash == Secrets.Hash(raw), ct);
        if (token is null) return null;
        if (token.RevokedAtUtc is { } revokedAt)
        {
            if (token.ReplacedByHash is null) return null;
            if (revokedAt > Now - RaceWindow) throw new RefreshRaceException();
            log.LogWarning("Refresh token reuse detected; revoking all sessions: UserId={UserId}", [token.UserId]);
            await RevokeAllAsync(token.UserId, ct);
            return null;
        }
        if (token.ExpiresAtUtc <= Now) return null;

        var nextRaw = Secrets.NewToken();
        var nextHash = Secrets.Hash(nextRaw);
        var now = Now;
        var won = await db.RefreshTokens.Where(t => t.RefreshTokenId == token.RefreshTokenId && t.RevokedAtUtc == null)
            .ExecuteUpdateAsync(set => set.SetProperty(t => t.RevokedAtUtc, now).SetProperty(t => t.ReplacedByHash, nextHash), ct);
        if (won == 0) throw new RefreshRaceException();
        // The statement bypassed the change tracker: a copy this scope already holds must see it too.
        if (db.RefreshTokens.Local.FirstOrDefault(t => t.RefreshTokenId == token.RefreshTokenId) is { } held)
            (held.RevokedAtUtc, held.ReplacedByHash) = (now, nextHash);
        await AddAsync(token.UserId, token.SessionId, userAgent ?? token.UserAgent, ct, nextRaw);
        return (token.UserId, token.SessionId, nextRaw);
    }

    /// <summary>Signs a device out: its whole session.</summary>
    public async Task RevokeAsync(string raw, CancellationToken ct)
    {
        var token = await db.RefreshTokens.SingleOrDefaultAsync(t => t.TokenHash == Secrets.Hash(raw), ct);
        if (token is not null) await RevokeSessionAsync(token.UserId, token.SessionId, ct);
    }

    public Task<bool> RevokeSessionAsync(long userId, Guid sessionId, CancellationToken ct) =>
        RevokeWhereAsync(t => t.UserId == userId && t.SessionId == sessionId, ct);

    public Task<bool> RevokeAllAsync(long userId, CancellationToken ct) => RevokeWhereAsync(t => t.UserId == userId, ct);

    /// <summary>Through tracked rows (not a bulk update), so tokens this request already loaded see it too.</summary>
    private async Task<bool> RevokeWhereAsync(System.Linq.Expressions.Expression<Func<RefreshToken, bool>> which, CancellationToken ct)
    {
        var live = await db.RefreshTokens.Where(which).Where(t => t.RevokedAtUtc == null).ToListAsync(ct);
        foreach (var t in live) t.RevokedAtUtc = Now;
        await db.SaveChangesAsync(ct);
        return live.Count > 0;
    }

    /// <summary>The user's signed-in devices: each session with a live token.</summary>
    public async Task<List<SessionInfo>> SessionsAsync(long userId, Guid? currentSession, CancellationToken ct)
    {
        var now = Now;
        var rows = await db.RefreshTokens.Where(t => t.UserId == userId).ToListAsync(ct);
        return rows.GroupBy(t => t.SessionId)
            .Where(g => g.Any(t => t.IsActive(now)))
            .Select(g =>
            {
                var live = g.Where(t => t.IsActive(now)).OrderByDescending(t => t.CreatedAtUtc).First();
                return new SessionInfo(g.Key, live.UserAgent, g.Min(t => t.CreatedAtUtc), live.CreatedAtUtc, g.Key == currentSession);
            })
            .OrderByDescending(s => s.LastUsedAtUtc)
            .ToList();
    }

    /// <summary>The cookie: HttpOnly, sent only to /api/auth, Lax (a top-level return from Google or Apple still
    /// carries it), Secure whenever the page is on https.</summary>
    public static void SetCookie(HttpContext ctx, string raw, DateTime expiresUtc) =>
        ctx.Response.Cookies.Append(CookieName, raw, new CookieOptions
        {
            HttpOnly = true,
            Secure = IsHttps(ctx),
            SameSite = SameSiteMode.Lax,
            Path = "/api/auth",
            Expires = expiresUtc,
        });

    public static void ClearCookie(HttpContext ctx) =>
        ctx.Response.Cookies.Delete(CookieName, new CookieOptions { Path = "/api/auth", Secure = IsHttps(ctx), SameSite = SameSiteMode.Lax, HttpOnly = true });

    /// <summary>Behind <c>tailscale serve</c> (or CloudFront) the request reaches Kestrel as http.</summary>
    public static bool IsHttps(HttpContext ctx) =>
        ctx.Request.IsHttps || string.Equals(ctx.Request.Headers["X-Forwarded-Proto"], "https", StringComparison.OrdinalIgnoreCase);
}
