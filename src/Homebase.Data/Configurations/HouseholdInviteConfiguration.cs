using Homebase.Data.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Homebase.Data.Configurations;

public sealed class HouseholdInviteConfiguration : IEntityTypeConfiguration<HouseholdInvite>
{
    public void Configure(EntityTypeBuilder<HouseholdInvite> b)
    {
        b.ToTable("HouseholdInvites");
        b.HasKey(i => i.HouseholdInviteId);
        b.Property(i => i.HouseholdInviteId).UseIdentityAlwaysColumn();
        b.Property(i => i.TokenHash).HasMaxLength(64).IsRequired();
        b.HasIndex(i => i.TokenHash).IsUnique();
        b.HasIndex(i => i.HouseholdId);
        b.HasOne<Household>().WithMany().HasForeignKey(i => i.HouseholdId).OnDelete(DeleteBehavior.Cascade);
    }
}
