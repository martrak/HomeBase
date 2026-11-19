using Homebase.Data.Shared.Entities;

namespace Homebase.Data.Entities;

/// <summary>Where an attached file is in its life. Stored as text.</summary>
public enum ImportStatus { Pending, Uploaded, Settled, Deleted }

/// <summary>
/// A file someone attached for the assistant. Kept only so Claude can read it and the reviewer can see the source
/// next to a proposal: settled once no pending proposal uses it, then deleted 30 days later. The row stays as a
/// record of where events came from. Proposals refer to it as <c>import:{ImportId}</c> in <c>source_ref</c>.
/// </summary>
public sealed class Import : EntityBase, IHouseholdEntity
{
    public long ImportId { get; set; }
    public long HouseholdId { get; set; }
    /// <summary>Key in the file store (a folder locally, S3 in the cloud): <c>households/{id}/imports/{importId}{ext}</c>.</summary>
    public string StorageKey { get; set; } = "";
    public string OriginalName { get; set; } = "";
    public string ContentType { get; set; } = "";
    public long SizeBytes { get; set; }
    public ImportStatus Status { get; set; }
    public DateTime? SettledAtUtc { get; set; }
}
