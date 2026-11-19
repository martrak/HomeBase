using Homebase.Data.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Homebase.Data.Configurations;

public sealed class AssistantTurnConfiguration : IEntityTypeConfiguration<AssistantTurn>
{
    public void Configure(EntityTypeBuilder<AssistantTurn> b)
    {
        b.ToTable("AssistantTurns");
        b.HasKey(t => t.TurnId);
        b.Property(t => t.TurnId).UseIdentityAlwaysColumn();
        b.Property(t => t.Status).HasConversion<string>().HasMaxLength(20);
        b.Property(t => t.CostUsd).HasPrecision(12, 6);
        b.Property(t => t.Error).HasMaxLength(500);
        // The rate limit counts a user's recent turns; "already running" looks for an unfinished one.
        b.HasIndex(t => new { t.UserId, t.CreatedAtUtc });
        b.HasIndex(t => t.Status);
        b.HasOne<Conversation>().WithMany().HasForeignKey(t => t.ConversationId).OnDelete(DeleteBehavior.Cascade);
    }
}
