using Homebase.Data.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Homebase.Data.Configurations;

public sealed class UserLoginConfiguration : IEntityTypeConfiguration<UserLogin>
{
    public void Configure(EntityTypeBuilder<UserLogin> b)
    {
        b.ToTable("UserLogins");
        b.HasKey(l => l.UserLoginId);
        b.Property(l => l.UserLoginId).UseIdentityAlwaysColumn();
        b.Property(l => l.Provider).HasMaxLength(20).IsRequired();
        b.Property(l => l.Subject).HasMaxLength(255).IsRequired();
        b.Property(l => l.Email).HasMaxLength(320);
        b.HasIndex(l => new { l.Provider, l.Subject }).IsUnique();
        b.HasIndex(l => l.UserId);
        b.HasOne<User>().WithMany().HasForeignKey(l => l.UserId).OnDelete(DeleteBehavior.Cascade);
    }
}
