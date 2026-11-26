using Amazon.CDK;
using Amazon.CDK.AWS.AppSync;
using Amazon.CDK.AWS.CloudFront;
using Amazon.CDK.AWS.CloudFront.Origins;
using Amazon.CDK.AWS.Events;
using Amazon.CDK.AWS.Events.Targets;
using Amazon.CDK.AWS.IAM;
using Amazon.CDK.AWS.Lambda;
using Amazon.CDK.AWS.Lambda.EventSources;
using Amazon.CDK.AWS.Logs;
using Amazon.CDK.AWS.S3;
using Amazon.CDK.AWS.S3.Deployment;
using Amazon.CDK.AWS.SQS;
using Amazon.CDK.AWS.SSM;
using Amazon.CDK.AwsApigatewayv2Integrations;
using Amazon.CDK.Triggers;
using Constructs;
using Code = Amazon.CDK.AWS.Lambda.Code;
using Function = Amazon.CDK.AWS.Lambda.Function;
using FunctionProps = Amazon.CDK.AWS.Lambda.FunctionProps;
using LogGroupProps = Amazon.CDK.AWS.Logs.LogGroupProps;
using FunctionRuntime = Amazon.CDK.AWS.CloudFront.FunctionRuntime;
using Distribution = Amazon.CDK.AWS.CloudFront.Distribution;
using HttpApi = Amazon.CDK.AWS.Apigatewayv2.HttpApi;
using HttpApiProps = Amazon.CDK.AWS.Apigatewayv2.HttpApiProps;

namespace Homebase.Infra;

public sealed class HomebaseStackProps : StackProps
{
    public required string Prefix { get; init; }
    public required string RepoRoot { get; init; }
}

/// <summary>
/// Homebase on AWS, with no domain of its own:
/// <code>
///   browser ──https──▶ CloudFront (https://dxxxx.cloudfront.net, AWS's certificate)
///                        ├─ /*      ▶ S3 (the built web app, private, origin access control)
///                        └─ /api/*  ▶ HTTP API ▶ API Lambda (ASP.NET)
///   browser ──wss────▶ AppSync Events (its own *.appsync-realtime-api domain and certificate)
///   API Lambda ─▶ SQS ─▶ turn worker Lambda ─▶ Claude; publishes the reply to AppSync
///   EventBridge ─▶ sweep Lambda (10 min), notifications Lambda (1 min)
///   deploy ─▶ migrate Lambda (EF Core migrations, before the API is updated)
/// </code>
/// Every function runs the same package (src/Homebase.Host published for Lambda) and picks its job from
/// HOMEBASE_ROLE. None sits in a VPC, so there's no NAT gateway; Postgres is a managed provider reached over TLS.
/// Settings and secrets are SSM parameters you create (see infra/README.md); the stack only creates
/// {prefix}/config/Auth/PublicBaseUrl, since it's the CloudFront address.
/// </summary>
public sealed class HomebaseStack : Stack
{
    public HomebaseStack(Construct scope, string id, HomebaseStackProps props) : base(scope, id, props)
    {
        var prefix = props.Prefix;
        var ssm = $"/{prefix}";
        var lambdaPackage = Path.Combine(props.RepoRoot, "artifacts", "lambda");
        var webBuild = Path.Combine(props.RepoRoot, "src", "Homebase.Host", "wwwroot");
        foreach (var (path, what) in new[] { (lambdaPackage, "the Lambda package"), (Path.Combine(webBuild, "index.html"), "the web app") })
            if (!File.Exists(path) && !Directory.Exists(path))
                throw new InvalidOperationException($"{what} isn't built ({path}). Run infra/deploy.ps1, which builds both first.");

        // A value only CloudFront knows to send, so the API refuses requests that skip it. The stack's own UUID:
        // stable across deploys, and not guessable from the outside.
        var originSecret = Fn.Select(2, Fn.Split("/", StackId));

        // ===== storage

        // The imports bucket's name is spelled out (not taken from the bucket) so the API function, the CSP and the
        // bucket's CORS rule can all refer to it without CloudFormation seeing a cycle between them.
        var importsBucketName = $"{prefix}-imports-{Account}-{Region}";
        var importsBucket = new Bucket(this, "Imports", new BucketProps
        {
            BucketName = importsBucketName,
            BlockPublicAccess = BlockPublicAccess.BLOCK_ALL,
            Encryption = BucketEncryption.S3_MANAGED,
            EnforceSSL = true,
            RemovalPolicy = RemovalPolicy.RETAIN,
            LifecycleRules =
            [
                // The app deletes files 30 days after their proposals settle; this is the backstop.
                new LifecycleRule { Id = "expire-imports", Prefix = "households/", Expiration = Duration.Days(90) },
                new LifecycleRule { Id = "abort-uploads", AbortIncompleteMultipartUploadAfter = Duration.Days(1) },
            ],
        });
        var importObjects = $"arn:{Partition}:s3:::{importsBucketName}/households/*";

        var webBucket = new Bucket(this, "Web", new BucketProps
        {
            BlockPublicAccess = BlockPublicAccess.BLOCK_ALL,
            Encryption = BucketEncryption.S3_MANAGED,
            EnforceSSL = true,
            RemovalPolicy = RemovalPolicy.DESTROY,
            AutoDeleteObjects = true,
        });

        // ===== the assistant's turn queue

        var turnsDlq = new Queue(this, "TurnsDlq", new QueueProps
        {
            RetentionPeriod = Duration.Days(14),
            Encryption = QueueEncryption.SQS_MANAGED,
        });
        var turnQueue = new Queue(this, "Turns", new QueueProps
        {
            // Longer than the worker's 15-minute timeout, so a running turn is never handed to a second worker.
            VisibilityTimeout = Duration.Minutes(16),
            RetentionPeriod = Duration.Hours(1),
            Encryption = QueueEncryption.SQS_MANAGED,
            // Once only: a turn that died partway may have applied tools, so it's never retried (the sweep fails it).
            DeadLetterQueue = new DeadLetterQueue { Queue = turnsDlq, MaxReceiveCount = 1 },
        });

        // ===== functions

        var code = Code.FromAsset(lambdaPackage);
        var baseEnv = new Dictionary<string, string>
        {
            ["ASPNETCORE_ENVIRONMENT"] = "Production",
            ["Cloud__SsmPrefix"] = ssm,
            ["Cloud__ImportsBucket"] = importsBucketName,
            ["Cloud__TurnQueueUrl"] = turnQueue.QueueUrl,
        };

        Function NewFunction(string role, int memory, Duration timeout, IDictionary<string, string>? env = null)
        {
            var name = $"{prefix}-{role}";
            var environment = new Dictionary<string, string>(baseEnv) { ["HOMEBASE_ROLE"] = role };
            foreach (var (k, v) in env ?? new Dictionary<string, string>()) environment[k] = v;
            var fn = new Function(this, $"{char.ToUpperInvariant(role[0])}{role[1..]}Function", new FunctionProps
            {
                FunctionName = name,
                Runtime = Runtime.DOTNET_10,
                Architecture = Architecture.ARM_64,
                // The executable-assembly model: Program.cs starts the Lambda runtime itself.
                Handler = "Homebase",
                Code = code,
                MemorySize = memory,
                Timeout = timeout,
                Environment = environment,
                LogGroup = new LogGroup(this, $"{char.ToUpperInvariant(role[0])}{role[1..]}Logs", new LogGroupProps
                {
                    LogGroupName = $"/aws/lambda/{name}",
                    Retention = RetentionDays.ONE_MONTH,
                    RemovalPolicy = RemovalPolicy.DESTROY,
                }),
            });
            // Every function reads {prefix}/config; SecureStrings use the account's aws/ssm key, which needs no grant.
            fn.AddToRolePolicy(ReadParameters($"{ssm}/config"));
            return fn;
        }

        var authorizerFn = NewFunction("authorizer", 1024, Duration.Seconds(10));

        // ===== realtime: AppSync Events. Browsers connect and subscribe through the Lambda authorizer (the same JWT
        // as the API); only IAM can publish, and only the server's functions hold that.
        var realtime = new EventApi(this, "Realtime", new EventApiProps
        {
            ApiName = $"{prefix}-realtime",
            AuthorizationConfig = new EventApiAuthConfig
            {
                AuthProviders =
                [
                    new AppSyncAuthProvider { AuthorizationType = AppSyncAuthorizationType.IAM },
                    new AppSyncAuthProvider
                    {
                        AuthorizationType = AppSyncAuthorizationType.LAMBDA,
                        LambdaAuthorizerConfig = new AppSyncLambdaAuthorizerConfig
                        {
                            Handler = authorizerFn,
                            // Never cached: each subscribe is checked against its own channel and the membership.
                            ResultsCacheTtl = Duration.Seconds(0),
                        },
                    },
                ],
                ConnectionAuthModeTypes = [AppSyncAuthorizationType.LAMBDA],
                DefaultSubscribeAuthModeTypes = [AppSyncAuthorizationType.LAMBDA],
                DefaultPublishAuthModeTypes = [AppSyncAuthorizationType.IAM],
            },
        });
        realtime.AddChannelNamespace("households");
        realtime.AddChannelNamespace("users");
        var realtimeEnv = new Dictionary<string, string>
        {
            ["Cloud__AppSyncHttpDomain"] = realtime.HttpDns,
            ["Cloud__AppSyncRealtimeDomain"] = realtime.RealtimeDns,
        };

        // 3008 MB for the CPU that comes with it (about two vCPUs): a cold start runs faster. It uses ~250 MB.
        var apiFn = NewFunction("api", 3008, Duration.Seconds(29), new Dictionary<string, string>(realtimeEnv)
        {
            ["Cloud__OriginSecret"] = originSecret,
        });
        // Data Protection keys (the sign-in state cookie), shared by every instance.
        apiFn.AddToRolePolicy(ReadParameters($"{ssm}/dataprotection"));
        apiFn.AddToRolePolicy(new PolicyStatement(new PolicyStatementProps
        {
            Actions = ["ssm:PutParameter"],
            Resources = [ParameterArn($"{ssm}/dataprotection/*")],
        }));
        apiFn.AddToRolePolicy(new PolicyStatement(new PolicyStatementProps
        {
            Actions = ["s3:PutObject", "s3:GetObject", "s3:DeleteObject"],
            Resources = [importObjects],
        }));
        turnQueue.GrantSendMessages(apiFn);
        realtime.GrantPublish(apiFn);

        var turnsFn = NewFunction("turns", 1024, Duration.Minutes(15), realtimeEnv);
        // The Claude key: only the turn worker can read {prefix}/assistant.
        turnsFn.AddToRolePolicy(ReadParameters($"{ssm}/assistant"));
        turnsFn.AddToRolePolicy(new PolicyStatement(new PolicyStatementProps { Actions = ["s3:GetObject"], Resources = [importObjects] }));
        turnsFn.AddEventSource(new SqsEventSource(turnQueue, new SqsEventSourceProps { BatchSize = 1 }));
        realtime.GrantPublish(turnsFn);

        var sweepFn = NewFunction("sweep", 1024, Duration.Minutes(5), realtimeEnv);
        sweepFn.AddToRolePolicy(new PolicyStatement(new PolicyStatementProps { Actions = ["s3:DeleteObject"], Resources = [importObjects] }));
        realtime.GrantPublish(sweepFn);
        // Warm ping: an HTTP API event for GET /api/auth/warm straight to the API function, every 15 minutes, so a
        // quiet spell doesn't leave the next page load on a cold start. It carries the origin secret, as CloudFront does.
        new Rule(this, "WarmSchedule", new RuleProps
        {
            Schedule = Schedule.Rate(Duration.Minutes(15)),
            Targets = [new LambdaFunction(apiFn, new LambdaFunctionProps
            {
                RetryAttempts = 0,
                Event = RuleTargetInput.FromObject(new Dictionary<string, object>
                {
                    ["version"] = "2.0",
                    ["routeKey"] = "$default",
                    ["rawPath"] = "/api/auth/warm",
                    ["rawQueryString"] = "",
                    ["headers"] = new Dictionary<string, object> { ["x-origin-verify"] = originSecret, ["user-agent"] = "homebase-warm" },
                    ["requestContext"] = new Dictionary<string, object>
                    {
                        ["http"] = new Dictionary<string, object> { ["method"] = "GET", ["path"] = "/api/auth/warm", ["protocol"] = "HTTP/1.1", ["sourceIp"] = "127.0.0.1", ["userAgent"] = "homebase-warm" },
                        ["requestId"] = "warm",
                        ["routeKey"] = "$default",
                        ["stage"] = "$default",
                    },
                    ["isBase64Encoded"] = false,
                }),
            })],
        });

        new Rule(this, "SweepSchedule", new RuleProps
        {
            Schedule = Schedule.Rate(Duration.Minutes(10)),
            Targets = [new LambdaFunction(sweepFn, new LambdaFunctionProps { RetryAttempts = 0 })],
        });

        var notifyFn = NewFunction("notify", 1024, Duration.Seconds(55), realtimeEnv);
        new Rule(this, "NotifySchedule", new RuleProps
        {
            Schedule = Schedule.Rate(Duration.Minutes(1)),
            Targets = [new LambdaFunction(notifyFn, new LambdaFunctionProps { RetryAttempts = 0 })],
        });

        // Migrations run once per deploy whose package changed, before the API function is updated, and never on a
        // cold start. A failure fails the deploy (and rolls it back) instead of serving a mismatched schema.
        var migrateFn = NewFunction("migrate", 1024, Duration.Minutes(5));
        new Trigger(this, "Migrate", new TriggerProps
        {
            Handler = migrateFn,
            Timeout = Duration.Minutes(5),
            ExecuteOnHandlerChange = true,
            ExecuteBefore = [apiFn],
        });

        // ===== the HTTP API, reached only through CloudFront (the API checks CloudFront's secret header)

        var httpApi = new HttpApi(this, "Api", new HttpApiProps
        {
            ApiName = $"{prefix}-api",
            DefaultIntegration = new HttpLambdaIntegration("ApiIntegration", apiFn),
        });
        var apiDomain = Fn.Select(2, Fn.Split("/", httpApi.ApiEndpoint));

        // ===== CloudFront: the one https origin for the page and its API

        // Tells the API who's asking and which address the page is on; CloudFront Functions can't set X-Forwarded-*.
        var apiViewerRequest = new Amazon.CDK.AWS.CloudFront.Function(this, "ApiViewerRequest", new Amazon.CDK.AWS.CloudFront.FunctionProps
        {
            Runtime = FunctionRuntime.JS_2_0,
            Code = FunctionCode.FromInline("""
                function handler(event) {
                  var r = event.request;
                  r.headers['x-homebase-host'] = { value: r.headers.host.value };
                  r.headers['x-homebase-client-ip'] = { value: event.viewer.ip };
                  return r;
                }
                """),
        });
        // The app is one page: any path without a file extension is index.html.
        var spaViewerRequest = new Amazon.CDK.AWS.CloudFront.Function(this, "SpaViewerRequest", new Amazon.CDK.AWS.CloudFront.FunctionProps
        {
            Runtime = FunctionRuntime.JS_2_0,
            Code = FunctionCode.FromInline("""
                function handler(event) {
                  var r = event.request;
                  var last = r.uri.substring(r.uri.lastIndexOf('/') + 1);
                  if (last.indexOf('.') === -1) r.uri = '/index.html';
                  return r;
                }
                """),
        });

        // The page's security headers (the host sets these itself locally). Attachments come from the imports bucket
        // (presigned GET for <img>, presigned PUT for uploads) and realtime from AppSync's WebSocket.
        var bucketHosts = $"https://{importsBucketName}.s3.{Region}.amazonaws.com https://{importsBucketName}.s3.amazonaws.com";
        var csp =
            "default-src 'none'; script-src 'self'; style-src 'self'; " +
            $"img-src 'self' data: blob: {bucketHosts}; font-src 'self' data:; " +
            $"connect-src 'self' {bucketHosts} wss://{realtime.RealtimeDns}; " +
            "worker-src 'self' blob:; manifest-src 'self'; base-uri 'none'; form-action 'none'; frame-ancestors 'none'; object-src 'none'";
        var pageHeaders = new ResponseHeadersPolicy(this, "PageHeaders", new ResponseHeadersPolicyProps
        {
            SecurityHeadersBehavior = new ResponseSecurityHeadersBehavior
            {
                ContentSecurityPolicy = new ResponseHeadersContentSecurityPolicy { ContentSecurityPolicy = csp, Override = true },
                ContentTypeOptions = new ResponseHeadersContentTypeOptions { Override = true },
                ReferrerPolicy = new ResponseHeadersReferrerPolicy { ReferrerPolicy = HeadersReferrerPolicy.NO_REFERRER, Override = true },
                StrictTransportSecurity = new ResponseHeadersStrictTransportSecurity { AccessControlMaxAge = Duration.Days(365), Override = true },
                FrameOptions = new ResponseHeadersFrameOptions { FrameOption = HeadersFrameOption.DENY, Override = true },
            },
        });

        var distribution = new Distribution(this, "Site", new DistributionProps
        {
            Comment = $"{prefix}: web app and API",
            PriceClass = PriceClass.PRICE_CLASS_100,
            HttpVersion = HttpVersion.HTTP2_AND_3,
            DefaultRootObject = "index.html",
            DefaultBehavior = new BehaviorOptions
            {
                Origin = S3BucketOrigin.WithOriginAccessControl(webBucket),
                ViewerProtocolPolicy = ViewerProtocolPolicy.REDIRECT_TO_HTTPS,
                CachePolicy = CachePolicy.CACHING_OPTIMIZED,
                ResponseHeadersPolicy = pageHeaders,
                Compress = true,
                FunctionAssociations = [new FunctionAssociation { Function = spaViewerRequest, EventType = FunctionEventType.VIEWER_REQUEST }],
            },
            AdditionalBehaviors = new Dictionary<string, IBehaviorOptions>
            {
                ["/api/*"] = new BehaviorOptions
                {
                    Origin = new HttpOrigin(apiDomain, new HttpOriginProps
                    {
                        ProtocolPolicy = OriginProtocolPolicy.HTTPS_ONLY,
                        CustomHeaders = new Dictionary<string, string> { ["X-Origin-Verify"] = originSecret },
                        ReadTimeout = Duration.Seconds(30),
                    }),
                    ViewerProtocolPolicy = ViewerProtocolPolicy.HTTPS_ONLY,
                    AllowedMethods = AllowedMethods.ALLOW_ALL,
                    CachePolicy = CachePolicy.CACHING_DISABLED,
                    // Cookies (the refresh cookie), Authorization, the query string and the body; not Host, which must
                    // be API Gateway's own name.
                    OriginRequestPolicy = OriginRequestPolicy.ALL_VIEWER_EXCEPT_HOST_HEADER,
                    FunctionAssociations = [new FunctionAssociation { Function = apiViewerRequest, EventType = FunctionEventType.VIEWER_REQUEST }],
                },
            },
        });
        var appUrl = $"https://{distribution.DistributionDomainName}";

        // The browser PUTs attachments straight to the bucket and reads them back.
        importsBucket.AddCorsRule(new CorsRule
        {
            AllowedMethods = [HttpMethods.PUT, HttpMethods.GET, HttpMethods.HEAD],
            AllowedOrigins = [appUrl],
            AllowedHeaders = ["Content-Type"],
            MaxAge = 3000,
        });

        // Sign-in redirect URIs are built from this. The functions read it from SSM at startup, so their
        // definitions don't depend on the distribution (which depends on the API function).
        new StringParameter(this, "PublicBaseUrl", new StringParameterProps
        {
            ParameterName = $"{ssm}/config/Auth/PublicBaseUrl",
            StringValue = appUrl,
        });

        // ===== the web app: hashed assets cached for a year, everything else revalidated on every load

        var assets = new BucketDeployment(this, "WebAssets", new BucketDeploymentProps
        {
            Sources = [Source.Asset(Path.Combine(webBuild, "assets"))],
            DestinationBucket = webBucket,
            DestinationKeyPrefix = "assets/",
            CacheControl = [Amazon.CDK.AWS.S3.Deployment.CacheControl.FromString("public, max-age=31536000, immutable")],
            // Old hashed files stay, so a page loaded before the deploy can still fetch its chunks.
            Prune = false,
        });
        var pages = new BucketDeployment(this, "WebPages", new BucketDeploymentProps
        {
            Sources = [Source.Asset(webBuild, new Amazon.CDK.AWS.S3.Assets.AssetOptions { Exclude = ["assets"] })],
            DestinationBucket = webBucket,
            CacheControl = [Amazon.CDK.AWS.S3.Deployment.CacheControl.FromString("no-cache")],
            Prune = false,
            Distribution = distribution,
            DistributionPaths = ["/*"],
        });
        pages.Node.AddDependency(assets);

        // ===== outputs

        new CfnOutput(this, "AppUrl", new CfnOutputProps { Value = appUrl, Description = "The app (https, AWS's certificate)" });
        new CfnOutput(this, "GoogleRedirectUri", new CfnOutputProps { Value = $"{appUrl}/api/auth/google/callback", Description = "Register in the Google OAuth client" });
        new CfnOutput(this, "AppleReturnUrl", new CfnOutputProps { Value = $"{appUrl}/api/auth/apple/callback", Description = "Register in the Apple Services ID" });
        new CfnOutput(this, "SsmPrefix", new CfnOutputProps { Value = ssm, Description = "Put settings under {prefix}/config and the Claude key under {prefix}/assistant" });
        new CfnOutput(this, "TurnsDeadLetterQueue", new CfnOutputProps { Value = turnsDlq.QueueUrl });
    }

    private PolicyStatement ReadParameters(string path) => new(new PolicyStatementProps
    {
        Actions = ["ssm:GetParametersByPath", "ssm:GetParameters", "ssm:GetParameter"],
        Resources = [ParameterArn(path), ParameterArn($"{path}/*")],
    });

    private string ParameterArn(string path) => $"arn:{Partition}:ssm:{Region}:{Account}:parameter{path}";

    public static string FindRepoRoot()
    {
        for (var dir = new DirectoryInfo(Directory.GetCurrentDirectory()); dir is not null; dir = dir.Parent)
            if (File.Exists(Path.Combine(dir.FullName, "Homebase.slnx"))) return dir.FullName;
        throw new InvalidOperationException("Run cdk from inside the Homebase repository.");
    }
}
