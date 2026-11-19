using System.Net;
using Homebase.Data;
using Homebase.Data.Shared;
using Homebase.Data.Shared.Interceptors;
using Homebase.Host.Calendar;
using Homebase.Host.Identity;
using Homebase.Host.Logging;
using Homebase.Host.Realtime;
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
        services.AddHttpContextAccessor();
        services.AddTransient(typeof(ICallSiteLogger<>), typeof(CallSiteLogger<>));

        // ---- database
        var connection = config.GetConnectionString("Homebase") ?? DesignTimeDbContextFactory.LocalConnection;
        services.AddScoped<AuditableEntitySaveChangesInterceptor>();
        services.AddDbContext<HomebaseDbContext>((sp, o) => o
            .UseNpgsql(connection)
            .AddInterceptors(sp.GetRequiredService<AuditableEntitySaveChangesInterceptor>()));

        // ---- who's acting: set once per scope by the request middleware or the job that opened the scope
        services.AddSingleton<LocalOwner>();
        services.AddScoped<ScopedCurrentUser>();
        services.AddScoped<ICurrentUserService>(sp => sp.GetRequiredService<ScopedCurrentUser>());

        // ---- the household calendar, one per request or job, loaded from Postgres
        services.AddScoped<HouseholdSession>();
        services.AddScoped<CalendarContext>();

        // ---- realtime: in-process locally (AppSync Events in the cloud)
        services.AddSingleton<LocalRealtimeHub>();
        services.AddSingleton<IRealtimePublisher>(sp => sp.GetRequiredService<LocalRealtimeHub>());
        services.AddSingleton<IChangeNotifier, RealtimeChangeNotifier>();

        // ---- attached files: a folder with signed URLs locally (S3 with presigned URLs in the cloud)
        services.AddSingleton<Files.LocalFileStore>();
        services.AddSingleton<Files.IFileStore>(sp => sp.GetRequiredService<Files.LocalFileStore>());
        services.AddScoped<Files.ImportService>();

        // ---- the assistant: turns queued on an in-process channel (SQS in the cloud), run by a background worker
        services.AddSingleton(Assistant.AssistantOptions.From(config));
        services.AddSingleton(TimeProvider.System);
        services.AddSingleton<Assistant.IClaudeClient, Assistant.AnthropicClaudeClient>();
        services.AddSingleton<Assistant.ChannelTurnQueue>();
        services.AddSingleton<Assistant.ITurnQueue>(sp => sp.GetRequiredService<Assistant.ChannelTurnQueue>());
        services.AddSingleton<Assistant.TurnCancellations>();
        services.AddScoped<Assistant.UsageLedger>();
        services.AddScoped<Assistant.AssistantService>();
        services.AddScoped<Assistant.AssistantTurnProcessor>();
        services.AddHostedService<Assistant.TurnWorker>();

        services.AddSingleton<FamilyPc.SqliteImporter>();
        services.AddSingleton<WebApi>();
        services.AddSingleton<ExpirySweepService>();
        services.AddHostedService(sp => sp.GetRequiredService<ExpirySweepService>());
        return services;
    }

    /// <summary>Local mode only: apply pending migrations and seed the local owner.</summary>
    public static async Task PrepareLocalAsync(this IServiceProvider services)
    {
        await using (var scope = services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<HomebaseDbContext>();
            await db.Database.MigrateAsync();
            await services.GetRequiredService<LocalOwner>().EnsureAsync(db, TimeZoneInfo.Local.Id);
        }
        var hub = services.GetRequiredService<LocalRealtimeHub>();
        services.GetRequiredService<IHostApplicationLifetime>().ApplicationStopping.Register(hub.CloseAll);
    }
}
