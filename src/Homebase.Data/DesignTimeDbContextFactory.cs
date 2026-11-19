using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Design;

namespace Homebase.Data;

/// <summary>Lets <c>dotnet ef</c> build the context without starting the host. Uses
/// <c>HOMEBASE_DB</c> if set, otherwise the local Docker database from docker-compose.yml.</summary>
public sealed class DesignTimeDbContextFactory : IDesignTimeDbContextFactory<HomebaseDbContext>
{
    public const string LocalConnection = "Host=localhost;Port=5433;Database=homebase;Username=homebase;Password=homebase-local";

    public HomebaseDbContext CreateDbContext(string[] args)
    {
        var options = new DbContextOptionsBuilder<HomebaseDbContext>()
            .UseNpgsql(Environment.GetEnvironmentVariable("HOMEBASE_DB") ?? LocalConnection)
            .Options;
        return new HomebaseDbContext(options, new Shared.SystemCurrentUserService());
    }
}
