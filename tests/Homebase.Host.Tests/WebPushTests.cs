using System.Security.Cryptography;
using System.Text;
using Homebase.Host.Notifications;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.Configuration;

namespace Homebase.Host.Tests;

/// <summary>Web Push: what's sent decrypts the way a browser does it (RFC 8291), and the keys and endpoints are checked.</summary>
public sealed class WebPushTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "homebase-push-tests", Guid.NewGuid().ToString("N"));

    [Fact]
    public void A_push_decrypts_with_the_devices_keys()
    {
        // The device (browser) side: its key pair and auth secret, as a subscription hands them over.
        using var ua = ECDiffieHellman.Create(ECCurve.NamedCurves.nistP256);
        var q = ua.ExportParameters(false).Q;
        byte[] uaPublic = [0x04, .. q.X!, .. q.Y!];
        var authSecret = RandomNumberGenerator.GetBytes(16);

        var message = WebPushSender.Encrypt("""{"title":"Today","body":"6pm Dentist"}"""u8.ToArray(), uaPublic, authSecret);

        // Header: salt(16) | record size(4) | key id length(1) | the server's ephemeral public key.
        var salt = message[..16];
        Assert.Equal(4096, (message[16] << 24) | (message[17] << 16) | (message[18] << 8) | message[19]);
        Assert.Equal(65, message[20]);
        var asPublic = message[21..86];
        var body = message[86..];

        using var server = ECDiffieHellman.Create(new ECParameters { Curve = ECCurve.NamedCurves.nistP256, Q = new ECPoint { X = asPublic[1..33], Y = asPublic[33..65] } });
        var shared = ua.DeriveRawSecretAgreement(server.PublicKey);
        var prkKey = HKDF.Extract(HashAlgorithmName.SHA256, shared, authSecret);
        var ikm = HKDF.Expand(HashAlgorithmName.SHA256, prkKey, 32, [.. "WebPush: info\0"u8, .. uaPublic, .. asPublic]);
        var prk = HKDF.Extract(HashAlgorithmName.SHA256, ikm, salt);
        var cek = HKDF.Expand(HashAlgorithmName.SHA256, prk, 16, "Content-Encoding: aes128gcm\0"u8.ToArray());
        var nonce = HKDF.Expand(HashAlgorithmName.SHA256, prk, 12, "Content-Encoding: nonce\0"u8.ToArray());
        var plain = new byte[body.Length - 16];
        using (var aes = new AesGcm(cek, 16)) aes.Decrypt(nonce, body[..^16], body[^16..], plain);

        Assert.Equal(0x02, plain[^1]);
        Assert.Equal("""{"title":"Today","body":"6pm Dentist"}""", Encoding.UTF8.GetString(plain[..^1]));
    }

    [Fact]
    public void Vapid_keys_are_made_once_and_kept()
    {
        var config = new ConfigurationBuilder().Build();
        var first = VapidKeys.Load(config, _dir);
        var again = VapidKeys.Load(config, _dir);
        Assert.Equal(first.PublicKey, again.PublicKey);
        Assert.Equal(65, WebEncoders.Base64UrlDecode(first.PublicKey).Length);

        // What one signs, the public key verifies.
        using var signer = again.Signer();
        var data = "hello"u8.ToArray();
        var signature = signer.SignData(data, HashAlgorithmName.SHA256);
        var q = WebEncoders.Base64UrlDecode(first.PublicKey);
        using var verifier = ECDsa.Create(new ECParameters { Curve = ECCurve.NamedCurves.nistP256, Q = new ECPoint { X = q[1..33], Y = q[33..65] } });
        Assert.True(verifier.VerifyData(data, signature, HashAlgorithmName.SHA256));
    }

    [Theory]
    [InlineData("https://web.push.apple.com/QGuQyavXutnMH...", true)]
    [InlineData("https://fcm.googleapis.com/fcm/send/abc", true)]
    [InlineData("https://updates.push.services.mozilla.com/wpush/v2/abc", true)]
    [InlineData("https://wns2-by3p.notify.windows.com/w/?token=abc", true)]
    [InlineData("http://web.push.apple.com/abc", false)]
    [InlineData("https://web.push.apple.com:8443/abc", false)]
    [InlineData("https://evilpush.apple.com.example.com/abc", false)]
    [InlineData("https://localhost/abc", false)]
    [InlineData("https://169.254.169.254/latest", false)]
    public void Only_known_push_services_are_sent_to(string endpoint, bool allowed) =>
        Assert.Equal(allowed, WebPushSender.IsPushEndpoint(endpoint));

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch (DirectoryNotFoundException) { }
    }
}
