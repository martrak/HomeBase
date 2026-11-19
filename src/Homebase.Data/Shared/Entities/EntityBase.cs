namespace Homebase.Data.Shared.Entities;

public abstract class EntityBase : IEntityBase
{
    public long? CreatedByUserId { get; set; }
    public DateTime CreatedAtUtc { get; set; }
    public long? UpdatedByUserId { get; set; }
    public DateTime? UpdatedAtUtc { get; set; }
}
