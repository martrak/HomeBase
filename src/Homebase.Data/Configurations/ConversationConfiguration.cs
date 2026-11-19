using Homebase.Data.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Homebase.Data.Configurations;

public sealed class ConversationConfiguration : IEntityTypeConfiguration<Conversation>
{
    public void Configure(EntityTypeBuilder<Conversation> b)
    {
        b.ToTable("Conversations");
        b.HasKey(c => c.ConversationId);
        b.Property(c => c.ConversationId).UseIdentityAlwaysColumn();
        b.Property(c => c.CostUsd).HasPrecision(12, 6);
        // A person's open conversation; the sweep finds idle ones.
        b.HasIndex(c => new { c.HouseholdId, c.UserId, c.ClosedAtUtc });
        b.HasIndex(c => c.LastActivityUtc);
        b.HasOne<Household>().WithMany().HasForeignKey(c => c.HouseholdId).OnDelete(DeleteBehavior.Cascade);
        b.HasOne<User>().WithMany().HasForeignKey(c => c.UserId).OnDelete(DeleteBehavior.Cascade);
    }
}
