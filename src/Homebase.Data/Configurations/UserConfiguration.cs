using Homebase.Data.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Homebase.Data.Configurations;

public sealed class UserConfiguration : IEntityTypeConfiguration<User>
{
    public void Configure(EntityTypeBuilder<User> b)
    {
        b.ToTable("Users");
        b.HasKey(u => u.UserId);
        b.Property(u => u.UserId).UseIdentityAlwaysColumn();
        b.Property(u => u.DisplayName).HasMaxLength(200).IsRequired();
        b.Property(u => u.GivenName).HasMaxLength(100);
        b.Property(u => u.FamilyName).HasMaxLength(100);
        b.Property(u => u.Email).HasMaxLength(320);
        b.Property(u => u.IsActive).HasDefaultValue(true);
        // Linking a second provider looks users up by verified email.
        b.HasIndex(u => u.Email);
    }
}
