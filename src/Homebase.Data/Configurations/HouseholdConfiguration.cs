using Homebase.Data.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Homebase.Data.Configurations;

public sealed class HouseholdConfiguration : IEntityTypeConfiguration<Household>
{
    public void Configure(EntityTypeBuilder<Household> b)
    {
        b.ToTable("Households");
        b.HasKey(h => h.HouseholdId);
        b.Property(h => h.HouseholdId).UseIdentityAlwaysColumn();
        b.Property(h => h.Name).HasMaxLength(200).IsRequired();
        b.Property(h => h.TimeZone).HasMaxLength(100).IsRequired();
        b.Property(h => h.LastSeq).HasDefaultValue(0L);
        b.Property(h => h.Version).HasDefaultValue(0L);
        b.Property(h => h.AssistantCeilingUsd).HasPrecision(10, 2);
    }
}
