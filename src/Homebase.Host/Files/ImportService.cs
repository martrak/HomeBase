using Homebase.Core;
using Homebase.Data;
using Homebase.Data.Entities;
using Homebase.Host.Logging;
using Microsoft.EntityFrameworkCore;

namespace Homebase.Host.Files;

/// <summary>A refused upload, with the message to show the person.</summary>
public sealed class ImportRefusedException(int status, string message) : Exception(message)
{
    public int Status { get; } = status;
}

/// <summary>
/// Attached files for the current household (scoped). The browser asks for an upload URL, PUTs the file straight
/// to the file store, then completes; the host never handles the bytes. Limits: 10 MB a file (the browser also
/// holds a message to 10 MB in total) and 1 GB stored per household. Retention is run by the expiry sweep.
/// </summary>
public sealed class ImportService(HomebaseDbContext db, IFileStore files, ICallSiteLogger<ImportService> log)
{
    public const long MaxFileBytes = 10L * 1024 * 1024;
    public const long HouseholdQuotaBytes = 1024L * 1024 * 1024;
    public static readonly TimeSpan KeepAfterSettled = TimeSpan.FromDays(30);
    public static readonly TimeSpan SettleUnusedAfter = TimeSpan.FromDays(1);
    public static readonly TimeSpan AbandonPendingAfter = TimeSpan.FromDays(1);

    /// <summary>The stored content type is decided here from the extension, never taken from the browser.</summary>
    public static readonly IReadOnlyDictionary<string, string> Types = new Dictionary<string, string>
    {
        [".png"] = "image/png", [".jpg"] = "image/jpeg", [".jpeg"] = "image/jpeg", [".gif"] = "image/gif", [".webp"] = "image/webp",
        [".heic"] = "image/heic", [".pdf"] = "application/pdf",
        [".ics"] = "text/calendar", [".txt"] = "text/plain", [".csv"] = "text/csv", [".eml"] = "message/rfc822",
        [".docx"] = "application/vnd.openxmlformats-officedocument.wordprocessingml.document",
        [".xlsx"] = "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet",
        [".xls"] = "application/vnd.ms-excel",
    };

    public const string RefPrefix = "import:";
    public static string SourceRef(long importId) => $"{RefPrefix}{importId}";
    public static long? IdFromSourceRef(string? sourceRef) =>
        sourceRef is not null && sourceRef.StartsWith(RefPrefix, StringComparison.Ordinal) && long.TryParse(sourceRef.AsSpan(RefPrefix.Length), out var id) ? id : null;

    public sealed record Started(long ImportId, UploadTarget Upload);
    public sealed record Info(long ImportId, string Name, string ContentType, long SizeBytes, string Status, string SourceRef);

    public async Task<Started> StartAsync(long householdId, string name, long size, CancellationToken ct)
    {
        var ext = Path.GetExtension(name).ToLowerInvariant();
        if (ext == ".doc") throw new ImportRefusedException(415, "Save it as PDF or .docx and try again.");
        if (!Types.TryGetValue(ext, out var contentType)) throw new ImportRefusedException(415, $"Can't attach {(ext.Length > 0 ? ext : "that kind of")} files.");
        if (size <= 0) throw new ImportRefusedException(400, "That file is empty.");
        if (size > MaxFileBytes) throw new ImportRefusedException(413, $"That file is {Mb(size)}; the limit is {Mb(MaxFileBytes)} a file.");

        var stored = await db.Imports.Where(i => i.Status != ImportStatus.Deleted).SumAsync(i => (long?)i.SizeBytes, ct) ?? 0;
        if (stored + size > HouseholdQuotaBytes)
            throw new ImportRefusedException(507, "Your household's stored files are full. Older sources are removed 30 days after they're reviewed.");

        var import = new Import
        {
            OriginalName = Path.GetFileName(name) is { Length: > 0 and <= 255 } n ? n : $"attachment{ext}",
            ContentType = contentType,
            SizeBytes = size,
            Status = ImportStatus.Pending,
            StorageKey = "",
        };
        db.Imports.Add(import);
        await db.SaveChangesAsync(ct);
        // The key uses the import's ID, never the person's file name.
        import.StorageKey = $"households/{householdId}/imports/{import.ImportId}{ext}";
        await db.SaveChangesAsync(ct);
        return new Started(import.ImportId, files.CreateUpload(import.StorageKey, contentType, MaxFileBytes));
    }

    public async Task<Info> CompleteAsync(long importId, CancellationToken ct)
    {
        var import = await db.Imports.SingleOrDefaultAsync(i => i.ImportId == importId, ct) ?? throw new ImportRefusedException(404, "Unknown attachment.");
        if (import.Status == ImportStatus.Pending)
        {
            var size = await files.SizeAsync(import.StorageKey, ct) ?? throw new ImportRefusedException(409, "The upload didn't arrive; try attaching it again.");
            // The local store refuses an oversized PUT itself; a presigned S3 PUT can't, so it's caught here.
            if (size > MaxFileBytes)
            {
                await files.DeleteAsync(import.StorageKey, ct);
                throw new ImportRefusedException(413, "That file is too large to attach.");
            }
            import.SizeBytes = size;
            import.Status = ImportStatus.Uploaded;
            await db.SaveChangesAsync(ct);
        }
        return ToInfo(import);
    }

    public async Task<Info?> GetAsync(long importId, CancellationToken ct) =>
        await db.Imports.AsNoTracking().SingleOrDefaultAsync(i => i.ImportId == importId, ct) is { } i ? ToInfo(i) : null;

    /// <summary>A short-lived link to the file, or null if it's gone (or never arrived).</summary>
    public async Task<string?> DownloadUrlAsync(long importId, CancellationToken ct)
    {
        var import = await db.Imports.AsNoTracking().SingleOrDefaultAsync(i => i.ImportId == importId, ct);
        return import is { Status: ImportStatus.Uploaded or ImportStatus.Settled }
            ? files.CreateDownloadUrl(import.StorageKey, import.ContentType, TimeSpan.FromMinutes(5))
            : null;
    }

    /// <summary>
    /// Retention for the current household, run by the sweep. <paramref name="pendingRefs"/> are the source_refs of
    /// proposals still awaiting review; <paramref name="anyRefs"/> those of every proposal.
    /// </summary>
    public async Task<int> ApplyRetentionAsync(IReadOnlySet<long> pendingRefs, IReadOnlySet<long> anyRefs, DateTime nowUtc, CancellationToken ct)
    {
        var live = await db.Imports.Where(i => i.Status != ImportStatus.Deleted).ToListAsync(ct);
        var changed = 0;
        foreach (var i in live)
        {
            switch (i.Status)
            {
                case ImportStatus.Pending when i.CreatedAtUtc < nowUtc - AbandonPendingAfter:
                case ImportStatus.Settled when i.SettledAtUtc < nowUtc - KeepAfterSettled:
                    await files.DeleteAsync(i.StorageKey, ct);
                    i.Status = ImportStatus.Deleted;
                    changed++;
                    break;
                case ImportStatus.Uploaded when !pendingRefs.Contains(i.ImportId)
                                               && (anyRefs.Contains(i.ImportId) || i.CreatedAtUtc < nowUtc - SettleUnusedAfter):
                    i.Status = ImportStatus.Settled;
                    i.SettledAtUtc = nowUtc;
                    changed++;
                    break;
            }
        }
        if (changed > 0)
        {
            await db.SaveChangesAsync(ct);
            log.LogInformation("Import retention: Changed={Changed}", [changed]);
        }
        return changed;
    }

    /// <summary>The import IDs that proposals point at, all and still pending.</summary>
    public static (HashSet<long> Pending, HashSet<long> Any) ReferencedBy(IEnumerable<Proposal> proposals)
    {
        var pending = new HashSet<long>();
        var any = new HashSet<long>();
        foreach (var p in proposals)
        {
            if (IdFromSourceRef(p.Draft?.SourceRef) is not { } id) continue;
            any.Add(id);
            if (p.Status == ProposalStatus.Pending) pending.Add(id);
        }
        return (pending, any);
    }

    private static Info ToInfo(Import i) =>
        new(i.ImportId, i.OriginalName, i.ContentType, i.SizeBytes, i.Status.ToString().ToLowerInvariant(), SourceRef(i.ImportId));

    private static string Mb(long bytes) => $"{bytes / (1024.0 * 1024):0.#} MB";
}
