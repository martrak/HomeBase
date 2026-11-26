using System.Net;
using System.Text.Json.Nodes;
using Homebase.Data.Entities;
using Homebase.Host.Auth;
using Homebase.Host.Cloud;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace Homebase.Host.Tests;

/// <summary>The cloud's request guard and the realtime authorizer's refusals (the ones decided before the database).</summary>
public sealed class CloudTests
{
    private static readonly CloudSettings Settings = new() { SsmPrefix = "/homebase", OriginSecret = "origin-secret" };

    private static async Task<(HttpContext Ctx, bool Passed)> Guard(Action<HttpRequest> setup)
    {
        var ctx = new DefaultHttpContext();
        ctx.Connection.RemoteIpAddress = IPAddress.Parse("10.0.0.1");
        setup(ctx.Request);
        var passed = false;
        await Settings.ThroughCloudFrontOnly(ctx, _ => { passed = true; return Task.CompletedTask; });
        return (ctx, passed);
    }

    [Fact]
    public async Task A_request_that_skipped_CloudFront_is_refused()
    {
        var (ctx, passed) = await Guard(r => r.Headers[CloudSettings.OriginHeader] = "guess");
        Assert.False(passed);
        Assert.Equal(403, ctx.Response.StatusCode);
        (ctx, passed) = await Guard(_ => { });
        Assert.False(passed);
    }

    [Fact]
    public async Task Through_CloudFront_the_viewer_address_and_page_host_are_used()
    {
        var (ctx, passed) = await Guard(r =>
        {
            r.Headers[CloudSettings.OriginHeader] = "origin-secret";
            r.Headers[CloudSettings.ClientIpHeader] = "203.0.113.9";
            r.Headers[CloudSettings.ViewerHostHeader] = "d111111abcdef8.cloudfront.net";
            r.Headers["X-Forwarded-For"] = "203.0.113.9, 64.252.1.1";
        });
        Assert.True(passed);
        Assert.Equal("203.0.113.9", ctx.Connection.RemoteIpAddress!.ToString());
        Assert.Equal("d111111abcdef8.cloudfront.net", ctx.Request.Headers["X-Forwarded-Host"].ToString());
        Assert.False(ctx.Request.Headers.ContainsKey("X-Forwarded-For"));
        Assert.False(ctx.Request.Headers.ContainsKey(CloudSettings.OriginHeader));
        // The sign-in rate limit now partitions by the device, not CloudFront's edge.
        Assert.Equal("203.0.113.9", AuthEndpoints.ClientAddress(ctx));
    }

    private static ServiceProvider Services()
    {
        var auth = new AuthOptions { PublicBaseUrl = "https://x", JwtKey = new byte[48] };
        var services = new ServiceCollection();
        services.AddSingleton(auth);
        services.AddSingleton(TimeProvider.System);
        services.AddSingleton<AccessTokens>();
        services.AddScoped<Homebase.Host.Identity.ScopedCurrentUser>();
        return services.BuildServiceProvider();
    }

    private static JsonNode Request(string token, string operation, string? channel) => new JsonObject
    {
        ["authorizationToken"] = token,
        ["requestContext"] = new JsonObject { ["operation"] = operation, ["channel"] = channel },
    };

    private static bool Allowed(JsonNode answer) => answer["isAuthorized"]!.GetValue<bool>();

    [Fact]
    public async Task Authorizer_needs_a_valid_token_to_connect()
    {
        using var sp = Services();
        var (token, _) = sp.GetRequiredService<AccessTokens>().Create(7, 3, HouseholdRole.Owner);
        Assert.True(Allowed(await RealtimeAuthorizer.HandleAsync(sp, NullLogger.Instance, Request(token, "EVENT_CONNECT", null))));
        Assert.True(Allowed(await RealtimeAuthorizer.HandleAsync(sp, NullLogger.Instance, Request("Bearer " + token, "EVENT_CONNECT", null))));
        Assert.False(Allowed(await RealtimeAuthorizer.HandleAsync(sp, NullLogger.Instance, Request("", "EVENT_CONNECT", null))));
        Assert.False(Allowed(await RealtimeAuthorizer.HandleAsync(sp, NullLogger.Instance, Request(token + "x", "EVENT_CONNECT", null))));
    }

    [Fact]
    public async Task Authorizer_refuses_browser_publishing_and_other_peoples_channels()
    {
        using var sp = Services();
        var (token, _) = sp.GetRequiredService<AccessTokens>().Create(7, 3, HouseholdRole.Owner);
        Assert.False(Allowed(await RealtimeAuthorizer.HandleAsync(sp, NullLogger.Instance, Request(token, "EVENT_PUBLISH", "/households/3"))));
        Assert.False(Allowed(await RealtimeAuthorizer.HandleAsync(sp, NullLogger.Instance, Request(token, "EVENT_SUBSCRIBE", "/households/4"))));
        Assert.False(Allowed(await RealtimeAuthorizer.HandleAsync(sp, NullLogger.Instance, Request(token, "EVENT_SUBSCRIBE", "/users/8/turns"))));
    }
}
