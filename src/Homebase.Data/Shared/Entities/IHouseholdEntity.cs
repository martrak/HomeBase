namespace Homebase.Data.Shared.Entities;

/// <summary>A row that belongs to one household. The audit interceptor fills in <see cref="HouseholdId"/> on new
/// rows from the current user and refuses to save a row from another household.</summary>
public interface IHouseholdEntity
{
    long HouseholdId { get; set; }
}
