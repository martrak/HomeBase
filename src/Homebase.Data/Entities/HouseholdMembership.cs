using Homebase.Data.Shared.Entities;

namespace Homebase.Data.Entities;

/// <summary>Owner: everything, and invites. Adult: everything but invites. Viewer: sees the household, changes nothing.</summary>
public enum HouseholdRole { Owner, Adult, Viewer }

/// <summary>
/// A user's place in a household. Not filtered by household: it's what decides the household in the first place,
/// so it's read at sign-in and by the request middleware, always by user.
/// </summary>
public sealed class HouseholdMembership : EntityBase
{
    public long HouseholdMembershipId { get; set; }
    public long UserId { get; set; }
    public long HouseholdId { get; set; }
    public HouseholdRole Role { get; set; }
    /// <summary>Optionally the calendar member this account is (a <c>Member.Id</c> in the household's store).</summary>
    public string? MemberId { get; set; }
    /// <summary>When this person's morning summary goes to their devices (household time); null: none.</summary>
    public TimeOnly? MorningSummaryAt { get; set; }
    /// <summary>How many minutes before leave-by time to remind them; null: no leave reminders.</summary>
    public int? LeaveReminderMinutes { get; set; }
    /// <summary>
    /// SHA-256 (hex) of the key in this person's calendar subscription link, for a phone's Calendar app; null: no link.
    /// The key itself is shown once, when it's made.
    /// </summary>
    public string? CalendarFeedTokenHash { get; set; }
    /// <summary>The same for their childcare-gaps calendar link (the calendar key above also opens it); null: none.</summary>
    public string? GapsCalendarTokenHash { get; set; }
    /// <summary>The same for their gaps widget link (the calendar key above also opens it); null: none.</summary>
    public string? GapsWidgetTokenHash { get; set; }
}
