using System.Net;
using System.Text.RegularExpressions;
using Amazon.S3;
using Amazon.S3.Model;
using Homebase.Host.Files;

namespace Homebase.Host.Cloud;

/// <summary>
/// Attachments in the private imports bucket. The browser PUTs straight to a presigned URL and reads through a
/// presigned GET; the API never carries the bytes. The bucket's own origin keeps a file from running as part of the
/// app, the way <see cref="LocalFileStore"/>'s sandbox header does locally.
/// </summary>
public sealed partial class S3FileStore(IAmazonS3 s3, CloudSettings settings) : IFileStore
{
    private static readonly TimeSpan UploadLifetime = TimeSpan.FromMinutes(15);
    private readonly string _bucket = CloudSettings.Required(settings.ImportsBucket, "Cloud:ImportsBucket");

    [GeneratedRegex(@"^households/\d+/imports/\d+\.[a-z0-9]{1,5}$")]
    private static partial Regex KeyShape();

    private static void CheckKey(string key)
    {
        if (!KeyShape().IsMatch(key)) throw new ArgumentException("Bad storage key.", nameof(key));
    }

    /// <summary>
    /// A presigned PUT can't cap the size by itself (only a POST policy can), so the size is checked when the upload is
    /// completed (<see cref="SizeAsync"/>, in <see cref="ImportService"/>) and an oversized object is deleted then.
    /// </summary>
    public UploadTarget CreateUpload(string key, string contentType, long maxBytes)
    {
        CheckKey(key);
        var url = s3.GetPreSignedURL(new GetPreSignedUrlRequest
        {
            BucketName = _bucket,
            Key = key,
            Verb = HttpVerb.PUT,
            ContentType = contentType,
            Expires = DateTime.UtcNow.Add(UploadLifetime),
        });
        return new UploadTarget(url, "PUT", new Dictionary<string, string> { ["Content-Type"] = contentType });
    }

    public string CreateDownloadUrl(string key, string contentType, TimeSpan lifetime)
    {
        CheckKey(key);
        var request = new GetPreSignedUrlRequest
        {
            BucketName = _bucket,
            Key = key,
            Verb = HttpVerb.GET,
            Expires = DateTime.UtcNow.Add(lifetime),
        };
        request.ResponseHeaderOverrides.ContentType = string.IsNullOrEmpty(contentType) ? "application/octet-stream" : contentType;
        request.ResponseHeaderOverrides.CacheControl = "private, max-age=300";
        return s3.GetPreSignedURL(request);
    }

    public async Task<long?> SizeAsync(string key, CancellationToken ct = default)
    {
        CheckKey(key);
        try
        {
            var meta = await s3.GetObjectMetadataAsync(_bucket, key, ct);
            return meta.ContentLength;
        }
        catch (AmazonS3Exception e) when (e.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
    }

    public async Task<byte[]?> ReadAllAsync(string key, CancellationToken ct = default)
    {
        CheckKey(key);
        try
        {
            using var response = await s3.GetObjectAsync(_bucket, key, ct);
            using var buffer = new MemoryStream();
            await response.ResponseStream.CopyToAsync(buffer, ct);
            return buffer.ToArray();
        }
        catch (AmazonS3Exception e) when (e.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
    }

    public async Task DeleteAsync(string key, CancellationToken ct = default)
    {
        CheckKey(key);
        await s3.DeleteObjectAsync(_bucket, key, ct);
    }
}
