using Homebase.Data.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Homebase.Data.Configurations;

public sealed class CalendarDocConfiguration : IEntityTypeConfiguration<CalendarDoc>
{
    public void Configure(EntityTypeBuilder<CalendarDoc> b)
    {
        b.ToTable("CalendarDocs");
        b.HasKey(d => new { d.HouseholdId, d.Kind, d.DocId });
        b.Property(d => d.Kind).HasMaxLength(20);
        b.Property(d => d.DocId).HasMaxLength(200);
        b.Property(d => d.Json).HasColumnType("jsonb").IsRequired();
        b.HasOne<Household>().WithMany().HasForeignKey(d => d.HouseholdId).OnDelete(DeleteBehavior.Cascade);
    }
}
