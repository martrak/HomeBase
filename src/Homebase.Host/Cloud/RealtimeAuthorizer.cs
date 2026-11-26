using System.Security.Claims;
using System.Text.Json.Nodes;
using Homebase.Host.Auth;
using Homebase.Host.Identity;
using Homebase.Host.Web;
using Microsoft.IdentityModel.JsonWebTokens;

namespace Homebase.Host.Cloud;

/// <summary>
/// The AppSync Events Lambda authorizer: the cloud's version of the checks <c>/api/realtime</c> makes locally.
/// Connecting needs a valid access token; subscribing needs the channel to be the person's own household
/// (<c>/households/{id}</c>) or their own assistant turns (<c>/users/{id}/turns</c>), and an active membership.
/// Publishing from a browser is always refused (the server publishes with IAM). Answers aren't cached, so every
/// subscribe is checked against the channel it asks for.
/// </summary>
public static class RealtimeAuthorizer
{
    public static async Task<JsonNode> HandleAsync(IServiceProvider services, ILogger log, JsonNode request)
    {
        var token = request["authorizationToken"]?.GetValue<string>() ?? "";
        if (token.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase)) token = token[7..];
        var context = request["requestContext"];
        var operation = context?["operation"]?.GetValue<string>() ?? "";
        var channel = context?["channel"]?.GetValue<string>() ?? "";

        var principal = await ValidateAsync(services, token);
        long? userId = principal is null ? null : AccessTokens.UserId(principal);
        long? householdId = principal is null ? null : AccessTokens.HouseholdId(principal);
        var (allowed, reason) = await DecideAsync(services, principal, userId, householdId, operation, channel);
        log.LogInformation("Realtime {Operation}: Channel={Channel} UserId={UserId} HouseholdId={HouseholdId} Allowed={Allowed} Reason={Reason}",
            operation, channel, userId, householdId, allowed, reason);
        return Answer(allowed);
    }

    private static async Task<(bool Allowed, string Reason)> DecideAsync(IServiceProvider services, ClaimsPrincipal? principal,
        long? userId, long? householdId, string operation, string channel)
    {
        if (principal is null || userId is null || householdId is null) return (false, "no valid token");
        switch (operation)
        {
            case "EVENT_CONNECT":
                return (true, "token valid");
            case "EVENT_SUBSCRIBE":
                await using (var scope = services.CreateAsyncScope())
                {
                    var user = scope.ServiceProvider.GetRequiredService<ScopedCurrentUser>();
                    user.Set(userId.Value, householdId.Value, principal);
                    if (!WebApi.MaySubscribe(user, channel)) return (false, "not this person's channel");
                    var membership = await scope.ServiceProvider.GetRequiredService<Accounts>().MembershipAsync(userId.Value, householdId.Value, CancellationToken.None);
                    return membership is { Active: true } ? (true, "member") : (false, "no active membership");
                }
            default:
                return (false, "browsers can't " + operation);
        }
    }

    private static async Task<ClaimsPrincipal?> ValidateAsync(IServiceProvider services, string token)
    {
        if (string.IsNullOrEmpty(token)) return null;
        var result = await new JsonWebTokenHandler { MapInboundClaims = false }
            .ValidateTokenAsync(token, AccessTokens.Validation(services.GetRequiredService<AuthOptions>()));
        return result.IsValid ? new ClaimsPrincipal(result.ClaimsIdentity) : null;
    }

    private static JsonNode Answer(bool allowed) => new JsonObject { ["isAuthorized"] = allowed, ["ttlOverride"] = 0 };
}
