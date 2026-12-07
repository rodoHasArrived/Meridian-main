namespace Meridian.Contracts.Workstation;

/// <summary>
/// Who a classification belongs to. A <c>personal</c> classification is visible to and editable by
/// its owner only; a <c>shared</c> classification is visible to every trade reader and editable only
/// with config authority.
/// </summary>
public static class AnalyticalClassificationScopes
{
    public const string Personal = "personal";
    public const string Shared = "shared";
}

/// <summary>One symbol placed in one bucket. A symbol sits in at most one bucket per classification.</summary>
public sealed record AnalyticalClassificationAssignmentDto(
    string Symbol,
    string Bucket);

/// <summary>
/// One immutable revision of a classification. <see cref="Change"/> is <c>Created</c>, <c>Revised</c>
/// or <c>Restored</c>; a restore copies an earlier revision forward as a new one and names it in
/// <see cref="RestoredFromRevision"/>, so no revision is ever rewritten.
/// </summary>
public sealed record AnalyticalClassificationRevisionDto(
    int Revision,
    string Name,
    string? Description,
    IReadOnlyList<string> Buckets,
    IReadOnlyList<AnalyticalClassificationAssignmentDto> Assignments,
    string ChangedBy,
    DateTimeOffset ChangedAtUtc,
    string Change,
    int? RestoredFromRevision);

/// <summary>
/// A user-defined analytical classification — sleeves, themes, issuer groups — that groups held
/// symbols for analysis. It never changes canonical instrument identity, asset class, accounting
/// treatment, collateral eligibility or restrictions; it only partitions exposure that the caller
/// can already read.
/// </summary>
/// <param name="CanEdit">Whether the caller may revise, restore or archive it.</param>
/// <param name="History">Every revision, newest first.</param>
/// <param name="CompatibilityNotes">
/// Stored fields this host does not recognize (from a newer or retired format). They are kept on
/// save, never silently dropped, and have no effect here.
/// </param>
public sealed record AnalyticalClassificationSchemeDto(
    string SchemeId,
    string Scope,
    string Owner,
    bool CanEdit,
    AnalyticalClassificationRevisionDto Current,
    IReadOnlyList<AnalyticalClassificationRevisionDto> History,
    IReadOnlyList<string> CompatibilityNotes);

/// <summary>
/// The classifications the caller can see, with the limits the host enforces so clients can explain
/// them before a save is refused.
/// </summary>
public sealed record AnalyticalClassificationCatalogDto(
    IReadOnlyList<AnalyticalClassificationSchemeDto> Schemes,
    int MaxBuckets,
    int MaxAssignments,
    string UnclassifiedBucket,
    IReadOnlyList<string> ReservedNames,
    string Basis);

/// <summary>Creates a classification at revision 1.</summary>
public sealed record CreateAnalyticalClassificationRequest(
    string Name,
    string? Description,
    string Scope,
    IReadOnlyList<string> Buckets,
    IReadOnlyList<AnalyticalClassificationAssignmentDto> Assignments);

/// <summary>
/// Adds a revision. <see cref="ExpectedRevision"/> must equal the current revision so a concurrent
/// edit is refused instead of overwritten.
/// </summary>
public sealed record UpdateAnalyticalClassificationRequest(
    int ExpectedRevision,
    string Name,
    string? Description,
    IReadOnlyList<string> Buckets,
    IReadOnlyList<AnalyticalClassificationAssignmentDto> Assignments);

/// <summary>Copies <see cref="FromRevision"/> forward as a new revision.</summary>
public sealed record RestoreAnalyticalClassificationRequest(
    int ExpectedRevision,
    int FromRevision);

/// <summary>Hides a classification from the catalog. Its revisions are retained.</summary>
public sealed record ArchiveAnalyticalClassificationRequest(
    int ExpectedRevision);

/// <summary>
/// Exposure for one bucket, on the same basis as <c>/api/portfolio/exposure</c>: each run
/// contribution valued at its own cost basis and contract multiplier.
/// </summary>
/// <param name="ShareOfGross">This bucket's gross as a fraction (0–1) of the report's gross.</param>
public sealed record ClassifiedExposureBucketDto(
    string Bucket,
    bool IsUnclassified,
    decimal LongExposure,
    decimal ShortExposure,
    decimal GrossExposure,
    decimal NetExposure,
    decimal ShareOfGross,
    IReadOnlyList<string> Symbols);

/// <summary>
/// The caller's authorized cross-strategy exposure grouped by one classification revision. The
/// totals equal the ungrouped exposure report; the revision used is retained with the result.
/// </summary>
/// <param name="AssignedSymbolsNotHeld">Assigned symbols with no exposure the caller can see.</param>
public sealed record ClassifiedExposureReportDto(
    string SchemeId,
    string SchemeName,
    string Scope,
    int SchemeRevision,
    DateTimeOffset AsOf,
    decimal GrossExposure,
    decimal NetExposure,
    IReadOnlyList<ClassifiedExposureBucketDto> Buckets,
    IReadOnlyList<string> AssignedSymbolsNotHeld,
    string Basis);

/// <summary>A held symbol whose bucket a proposed revision would change.</summary>
public sealed record ClassificationSymbolMoveDto(
    string Symbol,
    string FromBucket,
    string ToBucket,
    decimal GrossExposure);

/// <summary>
/// What saving a proposed revision would change for the caller's current exposure. Nothing is saved.
/// </summary>
/// <param name="RevisionConflict">True when the classification moved past the expected revision.</param>
/// <param name="Unresolved">Consequences this preview cannot establish from the evidence it has.</param>
public sealed record ClassificationChangePreviewDto(
    string SchemeId,
    int CurrentRevision,
    bool RevisionConflict,
    ClassifiedExposureReportDto Before,
    ClassifiedExposureReportDto After,
    IReadOnlyList<ClassificationSymbolMoveDto> HeldSymbolMoves,
    IReadOnlyList<string> Unresolved);
