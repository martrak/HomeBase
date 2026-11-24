using Homebase.Data.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Homebase.Data.Configurations;

public sealed class NotificationSentConfiguration : IEntityTypeConfiguration<NotificationSent>
{
    public void Configure(EntityTypeBuilder<NotificationSent> b)
    {
        b.ToTable("NotificationsSent");
        b.HasKey(n => new { n.HouseholdId, n.UserId, n.Key });
        b.Property(n => n.Key).HasMaxLength(200);
        b.HasIndex(n => n.SentAtUtc);
        b.HasOne<Household>().WithMany().HasForeignKey(n => n.HouseholdId).OnDelete(DeleteBehavior.Cascade);
        b.HasOne<User>().WithMany().HasForeignKey(n => n.UserId).OnDelete(DeleteBehavior.Cascade);
    }
}
