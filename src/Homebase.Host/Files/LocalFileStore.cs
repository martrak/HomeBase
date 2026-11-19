using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace Homebase.Host.Files;

/// <summary>
/// The local stand-in for the S3 imports bucket: files under <c>{data}/files/{key}</c>, reached through URLs
/// signed with an HMAC key kept in the data folder, like presigned S3 URLs. The signature covers the method,
/// key, expiry and (for uploads) the size limit and content type, so a URL can't be reused for anything else.
/// The URLs carry their own authority: <c>/api/local/files</c> doesn't need the sign-in cookie.
/// </summary>
public sealed partial class LocalFileStore : IFileStore
{
    public const string RoutePrefix = "/api/local/files/";
    private static readonly TimeSpan UploadLifetime = TimeSpan.FromMinutes(15);

    private readonly string _root;
    private readonly byte[] _secret;

    public LocalFileStore(AppOptions options)
    {
        _root = Path.Combine(options.DataDirectory, "files");
        Directory.CreateDirectory(_root);
        _secret = LoadOrCreateSecret(Path.Combine(options.DataDirectory, "file-signing.key"));
    }

    [GeneratedRegex(@"^households/\d+/imports/\d+\.[a-z0-9]{1,5}$")]
    private static partial Regex KeyShape();

    public UploadTarget CreateUpload(string key, string contentType, long maxBytes)
    {
        CheckKey(key);
        var exp = DateTimeOffset.UtcNow.Add(UploadLifetime).ToUnixTimeSeconds();
        var sig = Sign("PUT", key, exp, maxBytes, contentType);
        var url = $"{RoutePrefix}{key}?exp={exp}&max={maxBytes}&sig={sig}";
        return new UploadTarget(url, "PUT", new Dictionary<string, string> { ["Content-Type"] = contentType });
    }

    public string CreateDownloadUrl(string key, string contentType, TimeSpan lifetime)
    {
        CheckKey(key);
        var exp = DateTimeOffset.UtcNow.Add(lifetime).ToUnixTimeSeconds();
        return $"{RoutePrefix}{key}?exp={exp}&type={Uri.EscapeDataString(contentType)}&sig={Sign("GET", key, exp, 0, contentType)}";
    }

    public Task<long?> SizeAsync(string key, CancellationToken ct = default)
    {
        var info = new FileInfo(PathFor(key));
        return Task.FromResult<long?>(info.Exists ? info.Length : null);
    }

    public async Task<byte[]?> ReadAllAsync(string key, CancellationToken ct = default)
    {
        var path = PathFor(key);
        return File.Exists(path) ? await File.ReadAllBytesAsync(path, ct) : null;
    }

    public Task DeleteAsync(string key, CancellationToken ct = default)
    {
        var path = PathFor(key);
        if (File.Exists(path)) File.Delete(path);
        return Task.CompletedTask;
    }

    // ------------------------------------------------------------------ the signed-URL endpoints

    /// <summary>PUT: stores the body if the signature, expiry, content type and size all check out.</summary>
    public async Task<IResult> HandlePutAsync(HttpContext ctx, string key)
    {
        var q = ctx.Request.Query;
        var contentType = ctx.Request.ContentType ?? "";
        if (!long.TryParse(q["max"], out var max) || !Verify("PUT", key, q["exp"], max, contentType, q["sig"]))
            return Results.StatusCode(StatusCodes.Status403Forbidden);
        if (ctx.Request.ContentLength is { } declared && declared > max) return Results.StatusCode(StatusCodes.Status413PayloadTooLarge);

        var path = PathFor(key);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var temp = path + ".uploading";
        long written = 0;
        await using (var fs = File.Create(temp))
        {
            var buffer = new byte[81920];
            int n;
            while ((n = await ctx.Request.Body.ReadAsync(buffer, ctx.RequestAborted)) > 0)
            {
                written += n;
                if (written > max) { fs.Close(); File.Delete(temp); return Results.StatusCode(StatusCodes.Status413PayloadTooLarge); }
                await fs.WriteAsync(buffer.AsMemory(0, n), ctx.RequestAborted);
            }
        }
        File.Move(temp, path, overwrite: true);
        return Results.Ok();
    }

    /// <summary>GET: serves the file if the signature and expiry check out, sandboxed so it can't run as a page.</summary>
    public IResult HandleGet(HttpContext ctx, string key)
    {
        var q = ctx.Request.Query;
        var type = q["type"].ToString();
        if (!Verify("GET", key, q["exp"], 0, type, q["sig"])) return Results.StatusCode(StatusCodes.Status403Forbidden);
        var path = PathFor(key);
        if (!File.Exists(path)) return Results.NotFound();
        ctx.Response.Headers.ContentSecurityPolicy = "default-src 'none'; style-src 'unsafe-inline'; sandbox";
        ctx.Response.Headers.CacheControl = "private, max-age=300";
        return Results.File(path, string.IsNullOrEmpty(type) ? "application/octet-stream" : type);
    }

    // ------------------------------------------------------------------ helpers

    private string PathFor(string key)
    {
        CheckKey(key);
        return Path.Combine(_root, key.Replace('/', Path.DirectorySeparatorChar));
    }

    private static void CheckKey(string key)
    {
        if (!KeyShape().IsMatch(key)) throw new ArgumentException("Bad storage key.", nameof(key));
    }

    private string Sign(string method, string key, long exp, long max, string contentType)
    {
        var payload = Encoding.UTF8.GetBytes($"{method}\n{key}\n{exp}\n{max}\n{contentType}");
        return Convert.ToHexString(HMACSHA256.HashData(_secret, payload)).ToLowerInvariant();
    }

    private bool Verify(string method, string key, string? exp, long max, string contentType, string? sig)
    {
        if (!KeyShape().IsMatch(key) || sig is null || !long.TryParse(exp, NumberStyles.None, CultureInfo.InvariantCulture, out var e)) return false;
        if (DateTimeOffset.UtcNow.ToUnixTimeSeconds() > e) return false;
        var expected = Encoding.ASCII.GetBytes(Sign(method, key, e, max, contentType));
        return CryptographicOperations.FixedTimeEquals(expected, Encoding.ASCII.GetBytes(sig));
    }

    private static byte[] LoadOrCreateSecret(string path)
    {
        try
        {
            var existing = File.ReadAllBytes(path);
            if (existing.Length >= 32) return existing;
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
        var secret = RandomNumberGenerator.GetBytes(32);
        File.WriteAllBytes(path, secret);
        return secret;
    }
}
