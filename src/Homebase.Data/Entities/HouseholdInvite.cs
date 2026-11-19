using Homebase.Data.Shared.Entities;

namespace Homebase.Data.Entities;

/// <summary>
/// A link an owner shares so others can join the household as adults. Anyone who signs in through it before it
/// expires joins; the owner can revoke it. Only the SHA-256 of the link's token is stored. Not filtered by
/// household: it's looked up by token at sign-in, before there is a household in context.
/// </summary>
public sealed class HouseholdInvite : EntityBase
{
    public long HouseholdInviteId { get; set; }
    public long HouseholdId { get; set; }
    public string TokenHash { get; set; } = "";
    public DateTime ExpiresAtUtc { get; set; }
    public DateTime? RevokedAtUtc { get; set; }
    public int TimesUsed { get; set; }
}
