using Homebase.Data.Shared.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace Homebase.Data.Shared.Interceptors;

/// <summary>
/// Fills in the audit fields from <see cref="ICurrentUserService"/> (ported from Contactify), and keeps
/// households apart: new household rows get the current household, and a save touching another household's
/// row throws. Together with the household query filter this stops one family's data reaching another's.
/// </summary>
public sealed class AuditableEntitySaveChangesInterceptor(ICurrentUserService currentUser) : SaveChangesInterceptor
{
    public override InterceptionResult<int> SavingChanges(DbContextEventData eventData, InterceptionResult<int> result)
    {
        Apply(eventData.Context);
        return base.SavingChanges(eventData, result);
    }

    public override ValueTask<InterceptionResult<int>> SavingChangesAsync(DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
    {
        Apply(eventData.Context);
        return base.SavingChangesAsync(eventData, result, cancellationToken);
    }

    private void Apply(DbContext? context)
    {
        if (context is null) return;
        var now = DateTime.UtcNow;
        var userId = currentUser.UserId;

        foreach (var entry in context.ChangeTracker.Entries())
        {
            if (entry.State is EntityState.Detached or EntityState.Unchanged) continue;
            if (entry.Entity is IHouseholdEntity owned) CheckHousehold(entry, owned);

            if (entry.Entity is not IEntityBase audited) continue;
            if (entry.State == EntityState.Added)
            {
                audited.CreatedAtUtc = now;
                audited.CreatedByUserId = userId;
            }
            if (entry.State is EntityState.Added or EntityState.Modified)
            {
                audited.UpdatedAtUtc = now;
                audited.UpdatedByUserId = userId;
            }
        }
    }

    private void CheckHousehold(EntityEntry entry, IHouseholdEntity owned)
    {
        var household = currentUser.HouseholdId
            ?? throw new InvalidOperationException($"Can't save a {entry.Metadata.ClrType.Name} without a household in context.");
        if (entry.State == EntityState.Added && owned.HouseholdId == 0) owned.HouseholdId = household;

        // For a modified or deleted row, the household it was loaded with counts, not one set since.
        var original = entry.State == EntityState.Added
            ? owned.HouseholdId
            : (long)entry.Property(nameof(IHouseholdEntity.HouseholdId)).OriginalValue!;
        if (original != household || owned.HouseholdId != household)
            throw new InvalidOperationException($"Refused to save a {entry.Metadata.ClrType.Name} belonging to another household.");
    }
}
