using System.Text.Json.Nodes;
using Amazon.Lambda.Core;
using Amazon.Lambda.RuntimeSupport;
using Amazon.Lambda.Serialization.SystemTextJson;
using Amazon.Lambda.SQSEvents;
using Homebase.Data;
using Homebase.Host.Assistant;
using Homebase.Host.Identity;
using Homebase.Host.Notifications;
using Homebase.Host.Web;
using Microsoft.EntityFrameworkCore;

namespace Homebase.Host.Cloud;

/// <summary>
/// Every Lambda function runs this one package (handler <c>Homebase</c>, the executable assembly) and picks its job
/// from <c>HOMEBASE_ROLE</c>:
/// <list type="bullet">
/// <item><c>api</c>: the ASP.NET app behind the HTTP API (CloudFront sends <c>/api/*</c> there).</item>
/// <item><c>turns</c>: runs one assistant turn per SQS message. The only role that reads <c>{prefix}/assistant</c>,
/// where the Claude key is.</item>
/// <item><c>sweep</c>: expires proposals, applies file retention, fails abandoned turns (EventBridge, every 10 minutes).</item>
/// <item><c>notify</c>: web push (EventBridge, every minute).</item>
/// <item><c>authorizer</c>: the AppSync Events Lambda authorizer (<see cref="RealtimeAuthorizer"/>).</item>
/// <item><c>migrate</c>: applies EF Core migrations; run by the deploy, never on a cold start.</item>
/// </list>
/// All of them register services through <see cref="HomebaseServices.AddHomebaseServices"/>, in cloud mode.
/// </summary>
public static class LambdaHost
{
    public static bool OnLambda => !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("AWS_LAMBDA_FUNCTION_NAME"));

    private static readonly AppOptions Options = new() { Cloud = true, DataDirectory = "/tmp/homebase" };

    public static async Task RunAsync()
    {
        var role = Environment.GetEnvironmentVariable("HOMEBASE_ROLE") ?? "api";
        if (role == "api")
        {
            await RunApiAsync();
            return;
        }

        var builder = Microsoft.Extensions.Hosting.Host.CreateApplicationBuilder();
        AddSettings(builder.Configuration, role);
        builder.Services.AddHomebaseServices(builder.Configuration, builder.Logging, webHost: null, Options, HostMode.Cloud);
        using var host = builder.Build();
        var services = host.Services;
        var log = services.GetRequiredService<ILoggerFactory>().CreateLogger("Homebase.Lambda");
        var serializer = new DefaultLambdaJsonSerializer();

        switch (role)
        {
            case "turns":
                await LambdaBootstrapBuilder.Create<SQSEvent, SQSBatchResponse>((e, ctx) => RunTurnsAsync(services, log, e, ctx), serializer).Build().RunAsync();
                break;
            case "sweep":
                await Scheduled(serializer, ct => services.GetRequiredService<ExpirySweepService>().SweepAsync(ct));
                break;
            case "notify":
                await Scheduled(serializer, ct => services.GetRequiredService<NotificationWorker>().RunAsync(ct));
                break;
            case "authorizer":
                await LambdaBootstrapBuilder.Create<JsonNode, JsonNode>((e, _) => RealtimeAuthorizer.HandleAsync(services, log, e), serializer).Build().RunAsync();
                break;
            case "migrate":
                await Scheduled(serializer, async ct =>
                {
                    await using var scope = services.CreateAsyncScope();
                    var db = scope.ServiceProvider.GetRequiredService<HomebaseDbContext>();
                    var pending = (await db.Database.GetPendingMigrationsAsync(ct)).ToList();
                    await db.Database.MigrateAsync(ct);
                    log.LogInformation("Migrations applied: {Migrations}", string.Join(", ", pending));
                });
                break;
            default:
                throw new InvalidOperationException($"Unknown HOMEBASE_ROLE '{role}'.");
        }
    }

    /// <summary>
    /// Settings from SSM Parameter Store, loaded once per cold start: <c>{prefix}/config/Auth/JwtSecret</c> becomes
    /// <c>Auth:JwtSecret</c>, and so on. The Claude key sits under <c>{prefix}/assistant</c>, loaded only by the turn
    /// worker (its IAM role is the only one that can read it).
    /// </summary>
    private static void AddSettings(IConfigurationManager config, string role)
    {
        var prefix = CloudSettings.From(config).SsmPrefix;
        config.AddSystemsManager($"{prefix}/config");
        if (role == "turns") config.AddSystemsManager($"{prefix}/assistant", optional: true);
        // The API takes the assistant as set up; the worker reports a missing key on the turn itself.
        if (role == "api") config["Assistant:KeyOnWorker"] = "true";
        // The running cost isn't shown in the cloud (set Assistant/ShowCost=true in SSM to bring it back).
        if (config["Assistant:ShowCost"] is null) config["Assistant:ShowCost"] = "false";
    }

    private static async Task RunApiAsync()
    {
        // The frontend is on S3 behind CloudFront, so the API serves no files; an empty web root in the only
        // writable folder keeps static-file middleware from looking in the read-only package.
        var webRoot = Directory.CreateDirectory(Path.Combine(Options.DataDirectory, "wwwroot")).FullName;
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions
        {
            Args = [],
            ContentRootPath = AppContext.BaseDirectory,
            WebRootPath = webRoot,
        });
        AddSettings(builder.Configuration, "api");
        builder.Services.AddAWSLambdaHosting(LambdaEventSource.HttpApi);
        builder.Services.AddHomebaseServices(builder.Configuration, builder.Logging, webHost: null, Options, HostMode.Cloud);
        var app = builder.Build();
        app.Services.GetRequiredService<WebApi>().Configure(app);
        await app.RunAsync();
    }

    /// <summary>An EventBridge rule or a deploy trigger: the event itself doesn't matter.</summary>
    private static Task Scheduled(DefaultLambdaJsonSerializer serializer, Func<CancellationToken, Task> run) =>
        LambdaBootstrapBuilder.Create<JsonNode?, JsonNode>(async (_, ctx) =>
        {
            using var cts = new CancellationTokenSource(Margin(ctx));
            await run(cts.Token);
            return new JsonObject { ["ok"] = true };
        }, serializer).Build().RunAsync();

    /// <summary>
    /// One message per invocation (batch size 1). A failure is never reported back for a retry: a turn that ran
    /// partway may have applied tools already. <see cref="AssistantTurnProcessor"/> records its own failures, and the
    /// sweep fails a turn whose worker died.
    /// </summary>
    private static async Task<SQSBatchResponse> RunTurnsAsync(IServiceProvider services, ILogger log, SQSEvent e, ILambdaContext ctx)
    {
        foreach (var record in e.Records)
        {
            TurnJob job;
            try { job = SqsTurnQueue.Parse(record.Body); }
            catch (Exception ex) { log.LogError(ex, "Unreadable turn message: MessageId={MessageId}", record.MessageId); continue; }

            using var cts = new CancellationTokenSource(Margin(ctx));
            try
            {
                await using var scope = services.CreateAsyncScope();
                scope.ServiceProvider.GetRequiredService<ScopedCurrentUser>().Set(job.UserId, job.HouseholdId);
                using (log.BeginScope(new Dictionary<string, object> { ["TurnId"] = job.TurnId, ["UserId"] = job.UserId, ["HouseholdId"] = job.HouseholdId, ["AwsRequestId"] = ctx.AwsRequestId }))
                    await scope.ServiceProvider.GetRequiredService<AssistantTurnProcessor>().RunAsync(job, cts.Token);
            }
            catch (Exception ex)
            {
                log.LogError(ex, "Assistant turn crashed: TurnId={TurnId}", job.TurnId);
            }
        }
        return new SQSBatchResponse();
    }

    /// <summary>Stop a little before Lambda's timeout, so the outcome is saved instead of the function being killed.</summary>
    private static TimeSpan Margin(ILambdaContext ctx)
    {
        var left = ctx.RemainingTime - TimeSpan.FromSeconds(20);
        return left > TimeSpan.FromSeconds(5) ? left : TimeSpan.FromSeconds(5);
    }
}
