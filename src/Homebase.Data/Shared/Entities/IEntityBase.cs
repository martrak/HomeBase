namespace Homebase.Data.Shared.Entities;

/// <summary>Row-level audit fields, filled in by <see cref="Interceptors.AuditableEntitySaveChangesInterceptor"/>.
/// A null user ID means the system (the expiry sweep, the importer).</summary>
public interface IEntityBase
{
    long? CreatedByUserId { get; set; }
    DateTime CreatedAtUtc { get; set; }
    long? UpdatedByUserId { get; set; }
    DateTime? UpdatedAtUtc { get; set; }
}
