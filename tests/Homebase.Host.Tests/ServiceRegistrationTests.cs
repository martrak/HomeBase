using Homebase.Data;
using Homebase.Data.Shared;
using Homebase.Host;
using Homebase.Host.Identity;
using Homebase.Host.Logging;
using Homebase.Host.Web;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.Configuration;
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

    private WebApplication BuildCloud()
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = "Production" });
        builder.Host.UseDefaultServiceProvider(o => { o.ValidateOnBuild = true; o.ValidateScopes = true; });
        builder.Configuration.AddInMemoryCollection(CloudConfig);
        builder.Services.AddHomebaseServices(builder.Configuration, builder.Logging, webHost: null,
            new AppOptions { DataDirectory = _dir, Cloud = true }, HostMode.Cloud);
        return builder.Build();
    }

    internal static readonly Dictionary<string, string?> CloudConfig = new()
    {
        ["ConnectionStrings:Homebase"] = "Host=localhost;Database=none",
        ["Auth:JwtSecret"] = new string('k', 48),
        ["Auth:PublicBaseUrl"] = "https://d111111abcdef8.cloudfront.net",
        ["Cloud:SsmPrefix"] = "/homebase",
        ["Cloud:OriginSecret"] = "origin-secret",
        ["Cloud:ImportsBucket"] = "homebase-imports-test",
        ["Cloud:TurnQueueUrl"] = "https://sqs.us-east-1.amazonaws.com/123456789012/turns",
        ["Cloud:AppSyncHttpDomain"] = "example.appsync-api.us-east-1.amazonaws.com",
        ["Cloud:AppSyncRealtimeDomain"] = "example.appsync-realtime-api.us-east-1.amazonaws.com",
    };

    [Fact]
    public void Cloud_mode_uses_the_AWS_implementations_and_no_timers()
    {
        // Listing the hosted services builds Data Protection's SSM client, which needs a region and credentials
        // (never used: nothing is called).
        Environment.SetEnvironmentVariable("AWS_REGION", "us-east-1");
        Environment.SetEnvironmentVariable("AWS_ACCESS_KEY_ID", "AKIDEXAMPLE");
        Environment.SetEnvironmentVariable("AWS_SECRET_ACCESS_KEY", "not-a-real-secret");
        using var app = BuildCloud();
        var services = app.Services.GetRequiredService<IServiceProviderIsService>();
        Assert.True(services.IsService(typeof(Homebase.Host.Cloud.CloudSettings)));
        Assert.False(services.IsService(typeof(Homebase.Host.Assistant.ChannelTurnQueue)));
        Assert.False(services.IsService(typeof(Homebase.Host.Files.LocalFileStore)));
        // Lambda freezes between invocations: EventBridge and SQS drive these instead of hosted timers.
        Assert.DoesNotContain(app.Services.GetServices<IHostedService>(), s => s is ExpirySweepService
            or Homebase.Host.Notifications.NotificationWorker or Homebase.Host.Assistant.TurnWorker);
        Assert.IsType<Homebase.Host.Cloud.AppSyncRealtimePublisher>(app.Services.GetRequiredService<Homebase.Host.Realtime.IRealtimePublisher>());
        Assert.NotNull(app.Services.GetRequiredService<ExpirySweepService>());
        // The S3 and SQS clients aren't resolved here (they'd look for AWS credentials); ValidateOnBuild has already
        // checked that the turn processor, the file store and the queue can be built.
    }

    [Fact]
    public void Cloud_mode_refuses_to_make_up_a_JWT_key()
    {
        var builder = WebApplication.CreateBuilder();
        builder.Configuration.AddInMemoryCollection(CloudConfig.Where(kv => kv.Key != "Auth:JwtSecret"));
        Assert.Throws<InvalidOperationException>(() => builder.Services.AddHomebaseServices(builder.Configuration, builder.Logging, null,
            new AppOptions { DataDirectory = _dir, Cloud = true }, HostMode.Cloud));
    }

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }
}
