using Homebase.Data.Entities;
using Microsoft.EntityFrameworkCore;

namespace Homebase.Data;

/// <summary>
/// Postgres through EF Core. Each entity's keys, indexes, column types and filters live in its own
/// <c>Configurations/*Configuration.cs</c>; migrations are always scaffolded (<c>build-and-migrate.ps1</c>).
/// </summary>
public sealed class HomebaseDbContext(DbContextOptions<HomebaseDbContext> options) : DbContext(options)
{
    public DbSet<Household> Households => Set<Household>();
    public DbSet<User> Users => Set<User>();

    protected override void OnModelCreating(ModelBuilder modelBuilder) =>
        modelBuilder.ApplyConfigurationsFromAssembly(typeof(HomebaseDbContext).Assembly);
}
