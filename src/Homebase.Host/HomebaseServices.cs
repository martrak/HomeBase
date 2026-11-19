using System.Net;
using Homebase.Core;
using Homebase.Data;
using Homebase.Data.Shared;
using Homebase.Data.Shared.Interceptors;
using Homebase.Host.Identity;
using Homebase.Host.Logging;
using Homebase.Host.Web;
using Microsoft.EntityFrameworkCore;

namespace Homebase.Host;

/// <summary>Which implementations sit behind the AWS-shaped interfaces. Only local exists so far.</summary>
public enum HostMode { Local, Cloud }

public static class HomebaseServices
{
    /// <summary>
    /// The one place services are registered. Every entry point (the Kestrel host now; the Lambda handlers,
    /// turn worker and sweep later) calls this, so a handler can't run with a dependency missing.
    /// </summary>
    public static IServiceCollection AddHomebaseServices(this IServiceCollection services, IConfiguration config,
        ILoggingBuilder logging, IWebHostBuilder? webHost, AppOptions options, HostMode mode)
    {
        if (mode != HostMode.Local) throw new NotSupportedException("Only local mode is implemented so far.");

        logging.ClearProviders();
        logging.AddJsonConsole(o => { o.IncludeScopes = true; o.UseUtcTimestamp = true; });

        webHost?.ConfigureKestrel(k =>
        {
            k.Listen(IPAddress.Loopback, options.Port);
            k.Limits.MaxRequestBodySize = 30 * 1024 * 1024;
        });

        services.AddSingleton(options);
        services.AddTransient(typeof(ICallSiteLogger<>), typeof(CallSiteLogger<>));

        // ---- database
        var connection = config.GetConnectionString("Homebase") ?? DesignTimeDbContextFactory.LocalConnection;
        services.AddScoped<AuditableEntitySaveChangesInterceptor>();
        services.AddDbContext<HomebaseDbContext>((sp, o) => o
            .UseNpgsql(connection)
            .AddInterceptors(sp.GetRequiredService<AuditableEntitySaveChangesInterceptor>()));

        // ---- who's acting: until sign-in exists (M5), everything runs as the seeded local owner
        services.AddSingleton<LocalOwner>();
        services.AddScoped<ICurrentUserService, LocalOwnerCurrentUserService>();
        services.AddScoped<SystemCurrentUserService>();

        // ---- calendar (still the single-household SQLite store; moves to Postgres in M2)
        services.AddSingleton(_ => new CalendarStore(options.DataDirectory));
        services.AddSingleton<ProposalService>();
        services.AddSingleton<AssistantTools>();
        services.AddSingleton(sp => new ToolRunner(sp.GetRequiredService<AssistantTools>().All));
        services.AddSingleton<EventHub>();
        services.AddSingleton<WebApi>();
        services.AddHostedService<ExpirySweepService>();
        return services;
    }

    /// <summary>Local mode only: apply pending migrations, seed the local owner, and wire store events to the hub.</summary>
    public static async Task PrepareLocalAsync(this IServiceProvider services)
    {
        await using (var scope = services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<HomebaseDbContext>();
            await db.Database.MigrateAsync();
            await services.GetRequiredService<LocalOwner>().EnsureAsync(db, services.GetRequiredService<CalendarStore>().Settings.TimeZone);
        }

        var hub = services.GetRequiredService<EventHub>();
        services.GetRequiredService<CalendarStore>().Changed += entity => hub.Publish("changed", new { entity });
        services.GetRequiredService<AssistantTools>().UiCommand += (type, payload) =>
            hub.Publish("ui", new System.Text.Json.Nodes.JsonObject { ["type"] = type, ["payload"] = payload });
        services.GetRequiredService<ToolRunner>().ToolCalled += (name, failed) => hub.Publish("tool", new { name, failed });
        services.GetRequiredService<IHostApplicationLifetime>().ApplicationStopping.Register(hub.CloseAll);
    }
}
