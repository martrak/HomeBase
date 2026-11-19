using Homebase.Data.Shared.Entities;

namespace Homebase.Data.Entities;

/// <summary>A person who signs in. Google/Apple logins, memberships and refresh tokens are added with sign-in (M5).</summary>
public sealed class User : EntityBase
{
    public long UserId { get; set; }
    public string DisplayName { get; set; } = "";
    public bool IsActive { get; set; } = true;
}
