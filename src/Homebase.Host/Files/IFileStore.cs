namespace Homebase.Host.Files;

/// <summary>Where the browser sends a file: a PUT to <see cref="Url"/> with these headers.</summary>
public sealed record UploadTarget(string Url, string Method, IReadOnlyDictionary<string, string> Headers);

/// <summary>
/// Stored files (attachments). In the cloud: a private S3 bucket with presigned PUT/GET URLs. Locally:
/// <see cref="LocalFileStore"/>, a folder with signed URLs served by the host. The browser talks to the URL it is
/// given either way, so its upload code doesn't change.
/// </summary>
public interface IFileStore
{
    /// <summary>A short-lived URL the browser can PUT one file to, refused if larger than <paramref name="maxBytes"/>.</summary>
    UploadTarget CreateUpload(string key, string contentType, long maxBytes);
    /// <summary>A short-lived URL to read a file (served with a sandboxing content policy).</summary>
    string CreateDownloadUrl(string key, string contentType, TimeSpan lifetime);
    /// <summary>The stored size, or null if nothing was uploaded.</summary>
    Task<long?> SizeAsync(string key, CancellationToken ct = default);
    Task<byte[]?> ReadAllAsync(string key, CancellationToken ct = default);
    Task DeleteAsync(string key, CancellationToken ct = default);
}
