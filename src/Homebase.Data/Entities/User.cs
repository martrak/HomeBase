using Homebase.Data.Shared.Entities;

namespace Homebase.Data.Entities;

/// <summary>A person who signs in, with Google or Apple (<see cref="UserLogin"/>). Belongs to a household through
/// <see cref="HouseholdMembership"/>.</summary>
public sealed class User : EntityBase
{
    public long UserId { get; set; }
    public string DisplayName { get; set; } = "";
    /// <summary>First and last name from the provider (Google's given_name/family_name, Apple's firstName/lastName).
    /// Filled once, at the first sign-in that has them; null if the provider never sent them.</summary>
    public string? GivenName { get; set; }
    public string? FamilyName { get; set; }
    /// <summary>From the provider at first sign-in; only used to link a second provider (when verified). Never overwritten.</summary>
    public string? Email { get; set; }
    public bool EmailVerified { get; set; }
    public bool IsActive { get; set; } = true;
    public DateTime? LastLoginAtUtc { get; set; }
}
