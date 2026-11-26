using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Homebase.Core;
using Homebase.Host.Realtime;

namespace Homebase.Host.Cloud;

/// <summary>
/// Publishes to AppSync Events over its HTTP endpoint (<c>POST https://{http domain}/event</c>), signed with the
/// function's IAM role (SigV4, service <c>appsync</c>): publishing is IAM-only, so browsers can subscribe but never
/// publish. Each event is <c>{ type, data }</c>, the same pair the local hub sends as an SSE event name and body.
/// </summary>
public sealed class AppSyncRealtimePublisher(IHttpClientFactory http, CloudSettings settings, ILogger<AppSyncRealtimePublisher> log) : IRealtimePublisher
{
    private readonly string _host = CloudSettings.Required(settings.AppSyncHttpDomain, "Cloud:AppSyncHttpDomain");

    /// <summary>Callers treat a lost event as harmless and swallow the failure, so it's logged here.</summary>
    public async Task PublishAsync(string channel, string type, object data, CancellationToken ct = default)
    {
        try { await SendAsync(channel, type, data, ct); }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            log.LogWarning(ex, "Realtime publish failed: Channel={Channel} Type={Type}", channel, type);
            throw;
        }
    }

    private async Task SendAsync(string channel, string type, object data, CancellationToken ct)
    {
        var node = data as JsonNode ?? JsonSerializer.SerializeToNode(data, Json.Web)!;
        var evt = new JsonObject { ["type"] = type, ["data"] = node.DeepClone() }.ToJsonString();
        var body = new JsonObject { ["channel"] = channel, ["events"] = new JsonArray(evt) }.ToJsonString();

        using var request = new HttpRequestMessage(HttpMethod.Post, $"https://{_host}/event")
        {
            Content = new StringContent(body, Encoding.UTF8, "application/json"),
        };
        Sign(request, _host, body);
        using var response = await http.CreateClient("appsync").SendAsync(request, ct);
        if (!response.IsSuccessStatusCode)
            throw new HttpRequestException($"AppSync publish failed ({(int)response.StatusCode}): {await response.Content.ReadAsStringAsync(ct)}");
    }

    /// <summary>SigV4 with the Lambda's own credentials, which the runtime puts in the environment.</summary>
    private static void Sign(HttpRequestMessage request, string host, string body)
    {
        var accessKey = Env("AWS_ACCESS_KEY_ID");
        var secretKey = Env("AWS_SECRET_ACCESS_KEY");
        var token = Environment.GetEnvironmentVariable("AWS_SESSION_TOKEN");
        var region = Env("AWS_REGION");
        const string service = "appsync";

        var now = DateTime.UtcNow;
        var amzDate = now.ToString("yyyyMMdd'T'HHmmss'Z'", CultureInfo.InvariantCulture);
        var day = now.ToString("yyyyMMdd", CultureInfo.InvariantCulture);
        var payloadHash = Hex(SHA256.HashData(Encoding.UTF8.GetBytes(body)));

        var headers = new SortedDictionary<string, string>(StringComparer.Ordinal)
        {
            ["content-type"] = "application/json; charset=utf-8",
            ["host"] = host,
            ["x-amz-date"] = amzDate,
        };
        if (!string.IsNullOrEmpty(token)) headers["x-amz-security-token"] = token;
        var signedHeaders = string.Join(';', headers.Keys);
        var canonical = $"POST\n/event\n\n{string.Concat(headers.Select(h => $"{h.Key}:{h.Value}\n"))}\n{signedHeaders}\n{payloadHash}";

        var scope = $"{day}/{region}/{service}/aws4_request";
        var toSign = $"AWS4-HMAC-SHA256\n{amzDate}\n{scope}\n{Hex(SHA256.HashData(Encoding.UTF8.GetBytes(canonical)))}";
        var key = Hmac(Hmac(Hmac(Hmac(Encoding.UTF8.GetBytes("AWS4" + secretKey), day), region), service), "aws4_request");
        var signature = Hex(Hmac(key, toSign));

        request.Headers.TryAddWithoutValidation("X-Amz-Date", amzDate);
        if (!string.IsNullOrEmpty(token)) request.Headers.TryAddWithoutValidation("X-Amz-Security-Token", token);
        request.Headers.TryAddWithoutValidation("Authorization",
            $"AWS4-HMAC-SHA256 Credential={accessKey}/{scope}, SignedHeaders={signedHeaders}, Signature={signature}");
    }

    private static string Env(string name) =>
        Environment.GetEnvironmentVariable(name) is { Length: > 0 } v ? v : throw new InvalidOperationException($"{name} isn't set.");

    private static byte[] Hmac(byte[] key, string data) => HMACSHA256.HashData(key, Encoding.UTF8.GetBytes(data));
    private static string Hex(byte[] bytes) => Convert.ToHexString(bytes).ToLowerInvariant();
}
