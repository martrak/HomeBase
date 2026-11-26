using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Homebase.Core;
using Microsoft.AspNetCore.WebUtilities;

namespace Homebase.Host.Notifications;

/// <summary>
/// The server's VAPID key pair (P-256), which identifies it to push services: browsers subscribe with the public
/// key, and every push is signed with the private one. From config (<c>Push:VapidPublicKey</c>,
/// <c>Push:VapidPrivateKey</c>, base64url) when set, otherwise generated once and kept in the data folder. Changing
/// it invalidates every subscription. In the cloud they come from SSM; carry the instance's keys across
/// (CLOUD_PWA_PLAN.md, phase 4, "Web push").
/// </summary>
public sealed class VapidKeys
{
    public string PublicKey { get; }
    private readonly ECParameters _private;

    private VapidKeys(ECParameters p)
    {
        _private = p;
        PublicKey = WebEncoders.Base64UrlEncode([0x04, .. p.Q.X!, .. p.Q.Y!]);
    }

    public ECDsa Signer() => ECDsa.Create(_private);

    public static VapidKeys Load(IConfiguration config, string dataDirectory, bool cloud = false)
    {
        if (config["Push:VapidPublicKey"] is { Length: > 0 } pub && config["Push:VapidPrivateKey"] is { Length: > 0 } priv)
            return From(pub, priv);
        // Each Lambda instance would make its own pair, and subscriptions made with one would fail on the others.
        if (cloud) throw new InvalidOperationException("Push:VapidPublicKey and Push:VapidPrivateKey aren't set (SSM: <prefix>/config/Push/…).");
        var file = Path.Combine(dataDirectory, "push", "vapid.json");
        if (File.Exists(file))
        {
            var saved = JsonNode.Parse(File.ReadAllText(file))!;
            return From(saved["publicKey"]!.GetValue<string>(), saved["privateKey"]!.GetValue<string>());
        }
        using var ecdsa = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var keys = new VapidKeys(ecdsa.ExportParameters(includePrivateParameters: true));
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        File.WriteAllText(file, new JsonObject { ["publicKey"] = keys.PublicKey, ["privateKey"] = WebEncoders.Base64UrlEncode(keys._private.D!) }.ToJsonString());
        return keys;
    }

    public static VapidKeys From(string publicKey, string privateKey)
    {
        var q = WebEncoders.Base64UrlDecode(publicKey);
        if (q.Length != 65 || q[0] != 0x04) throw new InvalidOperationException("Push:VapidPublicKey must be an uncompressed P-256 point (65 bytes, base64url).");
        return new VapidKeys(new ECParameters
        {
            Curve = ECCurve.NamedCurves.nistP256,
            Q = new ECPoint { X = q[1..33], Y = q[33..65] },
            D = WebEncoders.Base64UrlDecode(privateKey),
        });
    }
}

public enum PushResult { Sent, Gone, Failed }

/// <summary>
/// Sends Web Push messages (RFC 8030) encrypted with aes128gcm (RFC 8291) and signed with VAPID (RFC 8292), the
/// combination Apple, Google and Mozilla all accept. No library: .NET's ECDH, HKDF and AES-GCM do it.
/// </summary>
public sealed class WebPushSender(IHttpClientFactory http, VapidKeys keys, IConfiguration config, ILogger<WebPushSender> log)
{
    /// <summary>The push services a subscription may point at. Anything else is refused, so the server can't be
    /// made to POST to an arbitrary URL.</summary>
    private static readonly string[] PushHosts = ["push.apple.com", "fcm.googleapis.com", "push.services.mozilla.com", "notify.windows.com"];

    public static bool IsPushEndpoint(string endpoint) =>
        Uri.TryCreate(endpoint, UriKind.Absolute, out var u) && u.Scheme == Uri.UriSchemeHttps && u.IsDefaultPort
        && PushHosts.Any(h => u.Host.Equals(h, StringComparison.OrdinalIgnoreCase) || u.Host.EndsWith("." + h, StringComparison.OrdinalIgnoreCase));

    /// <summary>Who runs this server, which push services ask for. Not a person's address unless configured.</summary>
    private string Subject => config["Push:Subject"] is { Length: > 0 } s ? s : "mailto:notifications@homebase.local";

    public async Task<PushResult> SendAsync(string endpoint, string p256dh, string auth, object payload, int ttlSeconds, bool urgent, CancellationToken ct)
    {
        if (!IsPushEndpoint(endpoint)) return PushResult.Gone;
        var body = Encrypt(JsonSerializer.SerializeToUtf8Bytes(payload, Json.Web), WebEncoders.Base64UrlDecode(p256dh), WebEncoders.Base64UrlDecode(auth));
        using var request = new HttpRequestMessage(HttpMethod.Post, endpoint) { Content = new ByteArrayContent(body) };
        request.Content.Headers.ContentType = new("application/octet-stream");
        request.Content.Headers.ContentEncoding.Add("aes128gcm");
        request.Headers.Add("TTL", Math.Max(0, ttlSeconds).ToString(System.Globalization.CultureInfo.InvariantCulture));
        request.Headers.Add("Urgency", urgent ? "high" : "normal");
        request.Headers.TryAddWithoutValidation("Authorization", $"vapid t={Jwt(new Uri(endpoint))}, k={keys.PublicKey}");
        try
        {
            using var response = await http.CreateClient("push").SendAsync(request, ct);
            if (response.IsSuccessStatusCode) return PushResult.Sent;
            if (response.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.Gone) return PushResult.Gone;
            log.LogWarning("Push refused: Host={Host} Status={Status} Body={Body}", new Uri(endpoint).Host, (int)response.StatusCode,
                (await response.Content.ReadAsStringAsync(ct)) is var text && text.Length > 300 ? text[..300] : text);
            return PushResult.Failed;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException && !ct.IsCancellationRequested)
        {
            log.LogWarning(ex, "Push failed: Host={Host}", new Uri(endpoint).Host);
            return PushResult.Failed;
        }
    }

    /// <summary>The VAPID token for the push service's origin: ES256, valid 12 hours.</summary>
    private string Jwt(Uri endpoint)
    {
        static string B64(byte[] b) => WebEncoders.Base64UrlEncode(b);
        var header = B64("""{"typ":"JWT","alg":"ES256"}"""u8.ToArray());
        var claims = B64(Encoding.UTF8.GetBytes(new JsonObject
        {
            ["aud"] = endpoint.GetLeftPart(UriPartial.Authority),
            ["exp"] = DateTimeOffset.UtcNow.AddHours(12).ToUnixTimeSeconds(),
            ["sub"] = Subject,
        }.ToJsonString()));
        using var signer = keys.Signer();
        var signature = signer.SignData(Encoding.ASCII.GetBytes($"{header}.{claims}"), HashAlgorithmName.SHA256); // IEEE P1363 (r||s), as JWS wants
        return $"{header}.{claims}.{B64(signature)}";
    }

    /// <summary>
    /// RFC 8291 message encryption: an ephemeral ECDH key with the device's p256dh key, mixed with its auth secret,
    /// gives the content key and nonce; one aes128gcm record (RFC 8188) carries the payload.
    /// </summary>
    public static byte[] Encrypt(byte[] plaintext, byte[] uaPublic, byte[] authSecret)
    {
        using var ua = ECDiffieHellman.Create(new ECParameters { Curve = ECCurve.NamedCurves.nistP256, Q = new ECPoint { X = uaPublic[1..33], Y = uaPublic[33..65] } });
        using var ephemeral = ECDiffieHellman.Create(ECCurve.NamedCurves.nistP256);
        var p = ephemeral.ExportParameters(false);
        byte[] asPublic = [0x04, .. p.Q.X!, .. p.Q.Y!];
        var shared = ephemeral.DeriveRawSecretAgreement(ua.PublicKey);

        var prkKey = HKDF.Extract(HashAlgorithmName.SHA256, shared, authSecret);
        var ikm = HKDF.Expand(HashAlgorithmName.SHA256, prkKey, 32, [.. "WebPush: info\0"u8, .. uaPublic, .. asPublic]);
        var salt = RandomNumberGenerator.GetBytes(16);
        var prk = HKDF.Extract(HashAlgorithmName.SHA256, ikm, salt);
        var cek = HKDF.Expand(HashAlgorithmName.SHA256, prk, 16, "Content-Encoding: aes128gcm\0"u8.ToArray());
        var nonce = HKDF.Expand(HashAlgorithmName.SHA256, prk, 12, "Content-Encoding: nonce\0"u8.ToArray());

        byte[] padded = [.. plaintext, 0x02]; // the last (only) record's delimiter
        var cipher = new byte[padded.Length];
        var tag = new byte[16];
        using (var aes = new AesGcm(cek, 16)) aes.Encrypt(nonce, padded, cipher, tag);

        var recordSize = 4096;
        byte[] header = [.. salt, (byte)(recordSize >> 24), (byte)(recordSize >> 16), (byte)(recordSize >> 8), (byte)recordSize, (byte)asPublic.Length, .. asPublic];
        return [.. header, .. cipher, .. tag];
    }
}
