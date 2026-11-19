using Homebase.Data;
using Homebase.Data.Entities;
using Homebase.Host;
using Homebase.Host.Assistant;
using Homebase.Host.Calendar;
using Homebase.Host.Identity;
using Microsoft.AspNetCore.Builder;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Testcontainers.PostgreSql;

namespace Homebase.Data.Tests;

/// <summary>
/// One throwaway Postgres (Docker) for the whole test run, migrated once, with the host's real service
/// registration. Tests stay apart by each creating its own households.
/// </summary>
public sealed class PostgresFixture : IAsyncLifetime
{
    private readonly PostgreSqlContainer _pg = new PostgreSqlBuilder().WithImage("postgres:16").Build();
    private WebApplication? _app;
    public string DataDir { get; } = Path.Combine(Path.GetTempPath(), "homebase-data-tests", Guid.NewGuid().ToString("N"));

    public IServiceProvider Services => _app!.Services;
    public FakeClaude Claude { get; } = new();
    public TestClock Clock { get; } = new();

    public async Task InitializeAsync()
    {
        await _pg.StartAsync();
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = "Development" });
        builder.Configuration["ConnectionStrings:Homebase"] = _pg.GetConnectionString();
        builder.Configuration["ANTHROPIC_API_KEY"] = "test-key";
        builder.Services.AddHomebaseServices(builder.Configuration, builder.Logging, webHost: null,
            new AppOptions { DataDirectory = DataDir, Port = 0 }, HostMode.Local);
        // Claude and the clock are fakes; everything else is the host's real registration.
        builder.Services.AddSingleton<IClaudeClient>(Claude);
        builder.Services.AddSingleton<TimeProvider>(Clock);
        _app = builder.Build();
        await using var scope = Services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<HomebaseDbContext>().Database.MigrateAsync();
    }

    public async Task DisposeAsync()
    {
        if (_app is not null) await _app.DisposeAsync();
        await _pg.DisposeAsync();
        try { Directory.Delete(DataDir, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    /// <summary>Creates a user and a household (as the system).</summary>
    public async Task<(long UserId, long HouseholdId)> NewHouseholdAsync(string name = "Test")
    {
        await using var scope = Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<HomebaseDbContext>();
        var user = new User { DisplayName = $"{name} parent" };
        var household = new Household { Name = name, TimeZone = "America/New_York" };
        db.Users.Add(user);
        db.Households.Add(household);
        await db.SaveChangesAsync();
        return (user.UserId, household.HouseholdId);
    }

    /// <summary>A scope acting as <paramref name="userId"/> in <paramref name="householdId"/>, like a request or a job.</summary>
    public AsyncServiceScope As(long? userId, long householdId)
    {
        var scope = Services.CreateAsyncScope();
        scope.ServiceProvider.GetRequiredService<ScopedCurrentUser>().Set(userId, householdId);
        return scope;
    }

    public static CalendarContext Calendar(AsyncServiceScope scope) => scope.ServiceProvider.GetRequiredService<CalendarContext>();
    public static HomebaseDbContext Db(AsyncServiceScope scope) => scope.ServiceProvider.GetRequiredService<HomebaseDbContext>();
}

[CollectionDefinition(Name)]
public sealed class PostgresCollection : ICollectionFixture<PostgresFixture>
{
    public const string Name = "postgres";
}
