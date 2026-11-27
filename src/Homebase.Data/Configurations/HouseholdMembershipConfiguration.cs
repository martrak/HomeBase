using Homebase.Data.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Homebase.Data.Configurations;

public sealed class HouseholdMembershipConfiguration : IEntityTypeConfiguration<HouseholdMembership>
{
    public void Configure(EntityTypeBuilder<HouseholdMembership> b)
    {
        b.ToTable("HouseholdMemberships");
        b.HasKey(m => m.HouseholdMembershipId);
        b.Property(m => m.HouseholdMembershipId).UseIdentityAlwaysColumn();
        b.Property(m => m.Role).HasConversion<string>().HasMaxLength(20);
        b.Property(m => m.MemberId).HasMaxLength(100);
        b.HasIndex(m => new { m.UserId, m.HouseholdId }).IsUnique();
        b.HasIndex(m => m.HouseholdId);
        b.Property(m => m.CalendarFeedTokenHash).HasMaxLength(64);
        b.HasIndex(m => m.CalendarFeedTokenHash).IsUnique();
        b.HasOne<User>().WithMany().HasForeignKey(m => m.UserId).OnDelete(DeleteBehavior.Cascade);
        b.HasOne<Household>().WithMany().HasForeignKey(m => m.HouseholdId).OnDelete(DeleteBehavior.Cascade);
    }
}
