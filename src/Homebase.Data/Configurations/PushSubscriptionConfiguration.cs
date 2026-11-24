using Homebase.Data.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Homebase.Data.Configurations;

public sealed class PushSubscriptionConfiguration : IEntityTypeConfiguration<PushSubscription>
{
    public void Configure(EntityTypeBuilder<PushSubscription> b)
    {
        b.ToTable("PushSubscriptions");
        b.HasKey(s => s.PushSubscriptionId);
        b.Property(s => s.PushSubscriptionId).UseIdentityAlwaysColumn();
        b.Property(s => s.Endpoint).HasMaxLength(2000).IsRequired();
        b.Property(s => s.P256dh).HasMaxLength(200).IsRequired();
        b.Property(s => s.Auth).HasMaxLength(100).IsRequired();
        b.Property(s => s.UserAgent).HasMaxLength(500);
        b.HasIndex(s => s.Endpoint).IsUnique();
        b.HasIndex(s => s.UserId);
        b.HasOne<User>().WithMany().HasForeignKey(s => s.UserId).OnDelete(DeleteBehavior.Cascade);
    }
}
