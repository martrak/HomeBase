using System.Net;
using System.Security.Cryptography;
using System.Text;

namespace Homebase.Host.Cloud;

/// <summary>
/// Where the AWS pieces are, set by the CDK stack (<c>infra/</c>) as environment variables on each function:
/// <list type="bullet">
/// <item><c>Cloud:SsmPrefix</c>: settings are read from <c>{prefix}/config/…</c> (every function) and
/// <c>{prefix}/assistant/…</c> (the turn worker only); Data Protection keys live under <c>{prefix}/dataprotection</c>.</item>
/// <item><c>Cloud:OriginSecret</c>: CloudFront sends it as <c>X-Origin-Verify</c>, so a request straight to the
/// API Gateway address (which can't be switched off without a custom domain) is refused.</item>
/// <item><c>Cloud:ImportsBucket</c>, <c>Cloud:TurnQueueUrl</c>, <c>Cloud:AppSyncHttpDomain</c>,
/// <c>Cloud:AppSyncRealtimeDomain</c>.</item>
/// </list>
/// </summary>
public sealed class CloudSettings
{
    public const string OriginHeader = "X-Origin-Verify";
    /// <summary>Set by the CloudFront function on <c>/api/*</c> from the viewer's address.</summary>
    public const string ClientIpHeader = "X-Homebase-Client-Ip";
    /// <summary>Set by the same function from the viewer's Host header (CloudFront functions can't set X-Forwarded-*).</summary>
    public const string ViewerHostHeader = "X-Homebase-Host";

    public required string SsmPrefix { get; init; }
    public string? OriginSecret { get; init; }
    public string? ImportsBucket { get; init; }
    public string? TurnQueueUrl { get; init; }
    public string? AppSyncHttpDomain { get; init; }
    public string? AppSyncRealtimeDomain { get; init; }

    public string DataProtectionPath => $"{SsmPrefix}/dataprotection";

    public static CloudSettings From(IConfiguration config) => new()
    {
        SsmPrefix = (config["Cloud:SsmPrefix"] ?? "/homebase").TrimEnd('/'),
        OriginSecret = config["Cloud:OriginSecret"],
        ImportsBucket = config["Cloud:ImportsBucket"],
        TurnQueueUrl = config["Cloud:TurnQueueUrl"],
        AppSyncHttpDomain = config["Cloud:AppSyncHttpDomain"],
        AppSyncRealtimeDomain = config["Cloud:AppSyncRealtimeDomain"],
    };

    public static string Required(string? value, string name) =>
        string.IsNullOrWhiteSpace(value) ? throw new InvalidOperationException($"{name} isn't set.") : value;

    /// <summary>
    /// The first middleware in the cloud. Refuses anything that didn't come through CloudFront, then makes the request
    /// look like it does behind <c>tailscale serve</c>: the viewer's address (for the sign-in rate limit) instead of
    /// CloudFront's edge, and no <c>X-Forwarded-For</c> chain (its last entry is the edge, not the device).
    /// </summary>
    public async Task ThroughCloudFrontOnly(HttpContext ctx, RequestDelegate next)
    {
        var secret = Required(OriginSecret, "Cloud:OriginSecret");
        var sent = ctx.Request.Headers[OriginHeader].ToString();
        if (!CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(sent), Encoding.UTF8.GetBytes(secret)))
        {
            ctx.Response.StatusCode = StatusCodes.Status403Forbidden;
            return;
        }
        ctx.Request.Headers.Remove(OriginHeader);
        ctx.Request.Headers.Remove("X-Forwarded-For");
        // The address the page was loaded from (the CloudFront name), for the same-origin check on writes. The Host
        // header is API Gateway's own name by now.
        ctx.Request.Headers["X-Forwarded-Host"] = ctx.Request.Headers[ViewerHostHeader].ToString();
        if (IPAddress.TryParse(ctx.Request.Headers[ClientIpHeader].ToString(), out var ip)) ctx.Connection.RemoteIpAddress = ip;
        await next(ctx);
    }
}
