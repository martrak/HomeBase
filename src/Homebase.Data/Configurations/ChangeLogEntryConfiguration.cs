using Homebase.Data.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Homebase.Data.Configurations;

public sealed class ChangeLogEntryConfiguration : IEntityTypeConfiguration<ChangeLogEntry>
{
    public void Configure(EntityTypeBuilder<ChangeLogEntry> b)
    {
        b.ToTable("ChangeLog");
        // The key doubles as the (HouseholdId, Seq) index the history and undo read from, newest first.
        b.HasKey(c => new { c.HouseholdId, c.Seq });
        b.Property(c => c.Seq).ValueGeneratedNever();
        b.Property(c => c.Json).HasColumnType("jsonb").IsRequired();
        b.HasOne<Household>().WithMany().HasForeignKey(c => c.HouseholdId).OnDelete(DeleteBehavior.Cascade);
    }
}
