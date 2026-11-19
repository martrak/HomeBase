using Homebase.Data.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Homebase.Data.Configurations;

public sealed class HouseholdUsageConfiguration : IEntityTypeConfiguration<HouseholdUsage>
{
    public void Configure(EntityTypeBuilder<HouseholdUsage> b)
    {
        b.ToTable("HouseholdUsage");
        b.HasKey(u => new { u.HouseholdId, u.Month });
        b.Property(u => u.CostUsd).HasPrecision(12, 6);
        b.HasOne<Household>().WithMany().HasForeignKey(u => u.HouseholdId).OnDelete(DeleteBehavior.Cascade);
    }
}
