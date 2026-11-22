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
        // Invites made before roles were adults. The sentinel is a value never stored, so EF always writes the role.
        b.Property(i => i.Role).HasConversion<string>().HasMaxLength(20)
            .HasDefaultValue(HouseholdRole.Adult).HasSentinel((HouseholdRole)(-1));
        b.HasIndex(i => i.HouseholdId);
        b.HasOne<Household>().WithMany().HasForeignKey(i => i.HouseholdId).OnDelete(DeleteBehavior.Cascade);
    }
}
