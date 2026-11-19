using Homebase.Data;
using Homebase.Data.Shared;
using Homebase.Host;
using Homebase.Host.Identity;
using Homebase.Host.Logging;
using Homebase.Host.Web;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace Homebase.Host.Tests;

/// <summary>
/// Every entry point registers through <see cref="HomebaseServices.AddHomebaseServices"/>. Building the container
/// with validation catches a missing or mis-scoped dependency here instead of at runtime.
/// No database is touched: nothing is resolved that opens a connection.
/// </summary>
public sealed class ServiceRegistrationTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "homebase-host-tests", Guid.NewGuid().ToString("N"));

    private WebApplication Build()
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = "Development" });
        builder.Host.UseDefaultServiceProvider(o => { o.ValidateOnBuild = true; o.ValidateScopes = true; });
        builder.Services.AddHomebaseServices(builder.Configuration, builder.Logging, webHost: null,
            new AppOptions { DataDirectory = _dir, Port = 0 }, HostMode.Local);
        return builder.Build();
    }

    [Fact]
    public void Local_mode_container_builds_with_validation()
    {
        using var app = Build();
        Assert.NotNull(app.Services.GetRequiredService<WebApi>());
        Assert.Contains(app.Services.GetServices<IHostedService>(), s => s is ExpirySweepService);
    }

    [Fact]
    public void Request_scope_resolves_the_current_user_and_database()
    {
        using var app = Build();
        using var scope = app.Services.CreateScope();
        // The interface and the settable class are the same instance within a scope.
        Assert.Same(scope.ServiceProvider.GetRequiredService<ScopedCurrentUser>(), scope.ServiceProvider.GetRequiredService<ICurrentUserService>());
        Assert.NotNull(scope.ServiceProvider.GetRequiredService<HomebaseDbContext>());
        Assert.NotNull(scope.ServiceProvider.GetRequiredService<Homebase.Host.Calendar.CalendarContext>());
        Assert.NotNull(scope.ServiceProvider.GetRequiredService<ICallSiteLogger<WebApi>>());
    }

    [Fact]
    public void A_turn_job_scope_resolves_the_assistant()
    {
        using var app = Build();
        Assert.Contains(app.Services.GetServices<IHostedService>(), s => s is Homebase.Host.Assistant.TurnWorker);
        Assert.Same(app.Services.GetRequiredService<Homebase.Host.Assistant.ITurnQueue>(), app.Services.GetRequiredService<Homebase.Host.Assistant.ChannelTurnQueue>());
        using var scope = app.Services.CreateScope();
        Assert.NotNull(scope.ServiceProvider.GetRequiredService<Homebase.Host.Assistant.AssistantTurnProcessor>());
        Assert.NotNull(scope.ServiceProvider.GetRequiredService<Homebase.Host.Assistant.AssistantService>());
    }

    [Fact]
    public void Cloud_mode_is_not_implemented_yet()
    {
        var builder = WebApplication.CreateBuilder();
        Assert.Throws<NotSupportedException>(() => builder.Services.AddHomebaseServices(builder.Configuration, builder.Logging, null,
            new AppOptions { DataDirectory = _dir }, HostMode.Cloud));
    }

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }
}
