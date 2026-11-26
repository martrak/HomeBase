using System.Net;
using Homebase.Data;
using Homebase.Data.Shared;
using Homebase.Data.Shared.Interceptors;
using Homebase.Host.Calendar;
using Homebase.Host.Identity;
using Homebase.Host.Logging;
using Homebase.Host.Realtime;
using Homebase.Host.Web;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;

namespace Homebase.Host;

/// <summary>Which implementations sit behind the AWS-shaped interfaces: local stand-ins, or AWS on Lambda.</summary>
public enum HostMode { Local, Cloud }

public static class HomebaseServices
{
    /// <summary>
    /// The one place services are registered. Every entry point (the Kestrel host, and each Lambda role in
    /// <see cref="Cloud.LambdaHost"/>) calls this, so a handler can't run with a dependency missing.
    /// </summary>
    public static IServiceCollection AddHomebaseServices(this IServiceCollection services, IConfiguration config,
        ILoggingBuilder logging, IWebHostBuilder? webHost, AppOptions options, HostMode mode)
    {
        var cloud = mode == HostMode.Cloud;
        if (cloud != options.Cloud) throw new ArgumentException("AppOptions.Cloud must match the mode.", nameof(options));

        logging.ClearProviders();
        logging.AddJsonConsole(o => { o.IncludeScopes = true; o.UseUtcTimestamp = true; });

        webHost?.ConfigureKestrel(k =>
        {
            k.Listen(options.ListenAddress, options.Port);
            k.Limits.MaxRequestBodySize = 30 * 1024 * 1024;
        });

        services.AddSingleton(options);
        services.AddHttpContextAccessor();
        services.AddTransient(typeof(ICallSiteLogger<>), typeof(CallSiteLogger<>));

        // ---- database
        var connection = config.GetConnectionString("Homebase")
            ?? (cloud ? throw new InvalidOperationException("ConnectionStrings:Homebase isn't set (SSM: <prefix>/config/ConnectionStrings/Homebase).") : DesignTimeDbContextFactory.LocalConnection);
        services.AddScoped<AuditableEntitySaveChangesInterceptor>();
        services.AddDbContext<HomebaseDbContext>((sp, o) => o
            .UseNpgsql(connection)
            .AddInterceptors(sp.GetRequiredService<AuditableEntitySaveChangesInterceptor>()));

        // ---- sign-in: Google/Apple redirect sign-in, rotating refresh tokens, 15-minute access tokens
        var auth = Auth.AuthOptions.From(config, options);
        services.AddSingleton(auth);
        services.AddSingleton<Auth.AccessTokens>();
        services.AddSingleton<Auth.IProviderKeys, Auth.ProviderKeys>();
        services.AddSingleton<Auth.IdTokenValidator>();
        services.AddSingleton<Auth.ExternalSignIn>();
        services.AddScoped<Auth.RefreshTokens>();
        services.AddScoped<Auth.Accounts>();
        services.AddHttpClient("signin", c => c.Timeout = TimeSpan.FromSeconds(15));
        Auth.AuthEndpoints.AddPublicRateLimit(services, auth);
        // Encrypts the short-lived sign-in state cookie. Locally the keys live in the data folder; in the cloud in SSM,
        // shared by every instance (a sign-in can start on one and come back to another).
        var protection = services.AddDataProtection().SetApplicationName("Homebase");
        if (cloud) protection.PersistKeysToAWSSystemsManager(Cloud.CloudSettings.From(config).DataProtectionPath);
        else protection.PersistKeysToFileSystem(new DirectoryInfo(Path.Combine(options.DataDirectory, "keys")));
        services.AddAuthentication(JwtBearerDefaults.AuthenticationScheme).AddJwtBearer(o =>
        {
            o.MapInboundClaims = false;
            o.TokenValidationParameters = Auth.AccessTokens.Validation(auth);
            o.Events = new JwtBearerEvents
            {
                // EventSource can't send headers, so the realtime stream carries the token in its URL. Request
                // logging is at Warning, so the URL isn't logged.
                OnMessageReceived = ctx =>
                {
                    if (ctx.Request.Path.StartsWithSegments("/api/realtime") && ctx.Request.Query["access_token"] is { Count: > 0 } t)
                        ctx.Token = t.ToString();
                    return Task.CompletedTask;
                },
            };
        });

        // ---- who's acting: set once per scope by the request middleware or the job that opened the scope
        services.AddSingleton<LocalOwner>();
        services.AddScoped<ScopedCurrentUser>();
        services.AddScoped<ICurrentUserService>(sp => sp.GetRequiredService<ScopedCurrentUser>());

        // ---- the household calendar, one per request or job, loaded from Postgres
        services.AddScoped<HouseholdSession>();
        services.AddScoped<CalendarContext>();

        if (cloud) services.AddSingleton(Cloud.CloudSettings.From(config));

        // ---- realtime: in-process locally (served at /api/realtime), AppSync Events in the cloud
        services.AddSingleton<LocalRealtimeHub>();
        if (cloud)
        {
            services.AddHttpClient("appsync", c => c.Timeout = TimeSpan.FromSeconds(10));
            services.AddSingleton<IRealtimePublisher, Cloud.AppSyncRealtimePublisher>();
        }
        else services.AddSingleton<IRealtimePublisher>(sp => sp.GetRequiredService<LocalRealtimeHub>());
        services.AddSingleton<IChangeNotifier, RealtimeChangeNotifier>();

        // ---- attached files: a folder with signed URLs locally, S3 with presigned URLs in the cloud
        if (cloud)
        {
            services.AddSingleton<Amazon.S3.IAmazonS3>(_ => new Amazon.S3.AmazonS3Client());
            services.AddSingleton<Files.IFileStore, Cloud.S3FileStore>();
        }
        else
        {
            services.AddSingleton<Files.LocalFileStore>();
            services.AddSingleton<Files.IFileStore>(sp => sp.GetRequiredService<Files.LocalFileStore>());
        }
        services.AddScoped<Files.ImportService>();

        // ---- the assistant: turns queued on an in-process channel (SQS in the cloud), run by a background worker
        services.AddSingleton(Assistant.AssistantOptions.From(config));
        services.AddSingleton(TimeProvider.System);
        services.AddSingleton<Assistant.IClaudeClient, Assistant.AnthropicClaudeClient>();
        if (cloud)
        {
            services.AddSingleton<Amazon.SQS.IAmazonSQS>(_ => new Amazon.SQS.AmazonSQSClient());
            services.AddSingleton<Assistant.ITurnQueue, Cloud.SqsTurnQueue>();
        }
        else
        {
            services.AddSingleton<Assistant.ChannelTurnQueue>();
            services.AddSingleton<Assistant.ITurnQueue>(sp => sp.GetRequiredService<Assistant.ChannelTurnQueue>());
            services.AddHostedService<Assistant.TurnWorker>();
        }
        services.AddSingleton<Assistant.TurnCancellations>();
        services.AddScoped<Assistant.UsageLedger>();
        services.AddScoped<Assistant.AssistantService>();
        services.AddScoped<Assistant.AssistantTurnProcessor>();

        services.AddSingleton<FamilyPc.SqliteImporter>();
        services.AddSingleton<WebApi>();
        // ---- notifications: Web Push to Home Screen apps and browsers (morning summary, leave reminders)
        services.AddSingleton(sp => Notifications.VapidKeys.Load(config, options.DataDirectory, cloud));
        services.AddHttpClient("push", c => c.Timeout = TimeSpan.FromSeconds(15));
        services.AddSingleton<Notifications.WebPushSender>();
        services.AddScoped<Notifications.PushService>();
        // Timers locally; in the cloud EventBridge calls their RunAsync/SweepAsync through a Lambda role.
        services.AddSingleton<Notifications.NotificationWorker>();
        services.AddSingleton<ExpirySweepService>();
        if (!cloud)
        {
            services.AddHostedService(sp => sp.GetRequiredService<Notifications.NotificationWorker>());
            services.AddHostedService(sp => sp.GetRequiredService<ExpirySweepService>());
        }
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
