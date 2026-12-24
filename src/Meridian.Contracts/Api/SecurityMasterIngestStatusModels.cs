using System.Text.Json.Serialization;

namespace Meridian.Contracts.Api;

/// <summary>
/// Response payload for Security Master ingest status.
/// </summary>
public sealed class SecurityMasterIngestStatusResponse
{
    /// <summary>Missing when the live conflict query could not complete. Zero requires a successful read.</summary>
    [JsonPropertyName("openConflicts")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? OpenConflicts { get; set; }

    [JsonPropertyName("pendingRebuildConflictChecks")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? PendingRebuildConflictChecks { get; set; }

    [JsonPropertyName("lastInterrupted")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public SecurityMasterInterruptedImport? LastInterrupted { get; set; }

    [JsonPropertyName("isImportActive")]
    public bool IsImportActive { get; set; }

    [JsonPropertyName("activeImport")]
    public SecurityMasterActiveImportStatusResponse? ActiveImport { get; set; }

    [JsonPropertyName("lastCompleted")]
    public SecurityMasterCompletedImportStatusResponse? LastCompleted { get; set; }

    [JsonPropertyName("retrievedAtUtc")]
    public DateTimeOffset RetrievedAtUtc { get; set; }
}

/// <summary>
/// Active Security Master ingest progress.
/// </summary>
public sealed class SecurityMasterActiveImportStatusResponse
{
    [JsonPropertyName("fileExtension")]
    public string FileExtension { get; set; } = string.Empty;

    [JsonPropertyName("total")]
    public int Total { get; set; }

    [JsonPropertyName("processed")]
    public int Processed { get; set; }

    [JsonPropertyName("imported")]
    public int Imported { get; set; }

    [JsonPropertyName("skipped")]
    public int Skipped { get; set; }

    [JsonPropertyName("failed")]
    public int Failed { get; set; }

    [JsonPropertyName("startedAtUtc")]
    public DateTimeOffset StartedAtUtc { get; set; }

    [JsonPropertyName("updatedAtUtc")]
    public DateTimeOffset UpdatedAtUtc { get; set; }
}

/// <summary>
/// Summary of the last completed Security Master ingest.
/// </summary>
public sealed class SecurityMasterCompletedImportStatusResponse
{
    [JsonPropertyName("fileExtension")]
    public string FileExtension { get; set; } = string.Empty;

    [JsonPropertyName("total")]
    public int Total { get; set; }

    [JsonPropertyName("processed")]
    public int Processed { get; set; }

    [JsonPropertyName("imported")]
    public int Imported { get; set; }

    [JsonPropertyName("skipped")]
    public int Skipped { get; set; }

    [JsonPropertyName("failed")]
    public int Failed { get; set; }

    [JsonPropertyName("conflictComparisonAvailable")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? ConflictComparisonAvailable { get; set; }

    [JsonPropertyName("unconfirmedWrites")]
    public int UnconfirmedWrites { get; set; }

    /// <summary>Creation drafts staged for approval. They are not part of <c>imported</c>.</summary>
    [JsonPropertyName("draftsStaged")]
    public int DraftsStaged { get; set; }

    /// <summary>New securities refused because the host cannot stage drafts. They are part of <c>failed</c>.</summary>
    [JsonPropertyName("creationsRefused")]
    public int CreationsRefused { get; set; }

    [JsonPropertyName("conflictsDetected")]
    public int? ConflictsDetected { get; set; }

    /// <summary>The reason the file was refused before any row could be processed.</summary>
    [JsonPropertyName("fileError")]
    public string? FileError { get; set; }

    [JsonPropertyName("errorCount")]
    public int ErrorCount { get; set; }

    [JsonPropertyName("startedAtUtc")]
    public DateTimeOffset StartedAtUtc { get; set; }

    [JsonPropertyName("completedAtUtc")]
    public DateTimeOffset CompletedAtUtc { get; set; }
}

/// <summary>One source line or item. Unconfirmed writes require a lookup before any retry.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<SecurityMasterImportOutcome>))]
public enum SecurityMasterImportOutcome
{
    Created,

    /// <summary>The security is already mastered and the row changes nothing. The receipt names its owner.</summary>
    AlreadyMastered,
    InvalidRow,
    Refused,
    Unconfirmed,

    /// <summary>One mastered security owns the row's identity and the row differs. Nothing was written; amend that security.</summary>
    AmendmentRequired,

    /// <summary>An earlier row of the same file carries this row's primary identifier; this row was skipped.</summary>
    DuplicateRow,

    /// <summary>More than one mastered security claims the row's identifiers; nothing was picked or written.</summary>
    Ambiguous,

    /// <summary>A creation draft was staged for a second person's approval. The security does not exist yet.</summary>
    DraftStaged,

    /// <summary>An earlier creation draft of the same security is still open; nothing was written.</summary>
    DraftPending,

    /// <summary>New securities need independent approval and this host cannot stage a draft; nothing was written.</summary>
    ApprovalRequired,

    /// <summary>A reviewer rejected a draft that proposes exactly this row; nothing was written.</summary>
    DraftRejected
}

/// <summary>
/// Created identifies the confirmed stream and version. AlreadyMastered and AmendmentRequired carry the
/// ID of the security that owns the row's identity. DraftStaged and DraftPending carry the ID the draft
/// proposes, which no security has until the draft is published. Other outcomes carry the requested ID when
/// available. Only a confirmed write establishes the returned version.
/// </summary>
public sealed record SecurityMasterImportRowReceipt(int SourceRowNumber, SecurityMasterImportOutcome Outcome,
    Guid? SecurityId = null, long? StreamVersion = null)
{
    /// <summary>IDs opened or reopened by this write. Empty confirms zero. Null means unknown or no confirmed write.</summary>
    public IReadOnlyList<Guid>? ConflictIds { get; init; }

    /// <summary>Why the row was not created, for every outcome the import decided itself.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Message { get; init; }

    /// <summary>The staged or already open creation draft of a DraftStaged or DraftPending row.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Guid? PendingRevisionId { get; init; }

    /// <summary>
    /// The fields an AmendmentRequired row states differently from the mastered security, or a
    /// DraftPending row from its open draft.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<string>? ChangedFields { get; init; }

    /// <summary>The securities an Ambiguous row could mean.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<Guid>? CandidateSecurityIds { get; init; }
}

/// <summary>
/// Process-local recovery information for the most recent interruption, without file contents
/// or provider error text. A receipt for an in-flight write never asserts that it rolled back.
/// </summary>
public sealed record SecurityMasterInterruptedImport(Guid ImportId, string FileContentSha256,
    DateTimeOffset InterruptedAtUtc, int Total, int Imported, int Skipped, int Failed,
    int? NextUnattemptedSourceRow, IReadOnlyList<SecurityMasterImportRowReceipt> Rows);
