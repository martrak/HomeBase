using Homebase.Data.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Homebase.Data.Configurations;

public sealed class HouseholdWriteConfiguration : IEntityTypeConfiguration<HouseholdWrite>
{
    public void Configure(EntityTypeBuilder<HouseholdWrite> b)
    {
        b.ToTable("HouseholdWrites");
        b.HasKey(w => new { w.HouseholdId, w.Version });
        b.Property(w => w.Version).ValueGeneratedNever();
        b.Property(w => w.Entities).HasMaxLength(500).IsRequired();
        b.HasIndex(w => w.AtUtc);
        b.HasOne<Household>().WithMany().HasForeignKey(w => w.HouseholdId).OnDelete(DeleteBehavior.Cascade);
    }
}
