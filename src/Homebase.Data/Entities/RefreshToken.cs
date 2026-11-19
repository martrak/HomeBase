using Homebase.Data.Shared.Entities;

namespace Homebase.Data.Entities;

/// <summary>
/// One signed-in device (ported from Contactify). Only the SHA-256 of the token is stored. Every use rotates it:
/// the old row is revoked and points at its replacement, so presenting a rotated token again means it was copied,
/// and all the user's sessions are revoked.
/// </summary>
public sealed class RefreshToken : EntityBase
{
    public long RefreshTokenId { get; set; }
    public long UserId { get; set; }
    public string TokenHash { get; set; } = "";
    public DateTime ExpiresAtUtc { get; set; }
    public DateTime? RevokedAtUtc { get; set; }
    /// <summary>Hash of the token that replaced this one; set only by rotation.</summary>
    public string? ReplacedByHash { get; set; }
    /// <summary>Shared by every token of one sign-in on one device, so a device can be listed and signed out as one.</summary>
    public Guid SessionId { get; set; }
    public string? UserAgent { get; set; }

    public bool IsActive(DateTime nowUtc) => RevokedAtUtc is null && ExpiresAtUtc > nowUtc;
}
