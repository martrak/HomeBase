using Homebase.Data.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Homebase.Data.Configurations;

public sealed class ImportConfiguration : IEntityTypeConfiguration<Import>
{
    public void Configure(EntityTypeBuilder<Import> b)
    {
        b.ToTable("Imports");
        b.HasKey(i => i.ImportId);
        b.Property(i => i.ImportId).UseIdentityAlwaysColumn();
        b.Property(i => i.StorageKey).HasMaxLength(300).IsRequired();
        b.Property(i => i.OriginalName).HasMaxLength(255).IsRequired();
        b.Property(i => i.ContentType).HasMaxLength(100).IsRequired();
        b.Property(i => i.Status).HasConversion<string>().HasMaxLength(20);
        // The household quota sums live files; the sweep finds files to settle or delete.
        b.HasIndex(i => new { i.HouseholdId, i.Status });
        b.HasOne<Household>().WithMany().HasForeignKey(i => i.HouseholdId).OnDelete(DeleteBehavior.Cascade);
    }
}
