using Homebase.Data.Shared.Entities;

namespace Homebase.Data.Entities;

/// <summary>
/// A Google or Apple account that signs in as a <see cref="User"/>. Users are found by the provider's
/// <see cref="Subject"/> (its <c>sub</c>), never by email; one user can have both providers.
/// </summary>
public sealed class UserLogin : EntityBase
{
    public long UserLoginId { get; set; }
    public long UserId { get; set; }
    /// <summary><c>google</c> or <c>apple</c>.</summary>
    public string Provider { get; set; } = "";
    public string Subject { get; set; } = "";
    public string? Email { get; set; }
    public DateTime? LastUsedAtUtc { get; set; }
}
