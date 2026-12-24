namespace Meridian.Contracts.Workstation;

/// <summary>
/// The record a page in an investigation shows, when the host can tell from the page's route. Only
/// recognised routes carry one; any other page is kept as a route and is never checked for change.
/// </summary>
/// <param name="RecordType"><c>Instrument</c>, <c>ReconciliationCase</c> or <c>ReportRun</c>.</param>
public sealed record InvestigationRecordReferenceDto(string RecordType, string RecordId);

/// <summary>One page gathered for an investigation: a route to reopen, never a copy of a record.</summary>
/// <param name="Fingerprint">
/// The record's version and state when the page was added (for example <c>v3|Open</c>), or null when
/// the page shows no recognised record or the host could not read it then.
/// </param>
public sealed record InvestigationPageDto(
    string Route,
    string Label,
    DateTimeOffset AddedAt,
    InvestigationRecordReferenceDto? Record = null,
    string? Fingerprint = null);

/// <summary>
/// One of the signed-in operator's investigations: a question, the pages gathered to answer it, and
/// notes. It is personal working state. It is not a financial record, an approval or shared state,
/// and nothing in it can change a record.
/// </summary>
/// <param name="Revision">Increments on every change; changes must name the revision they read.</param>
public sealed record InvestigationDto(
    string InvestigationId,
    string Question,
    string Notes,
    long Revision,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt,
    IReadOnlyList<InvestigationPageDto> Pages);

/// <summary>A page to add, as the operator saw it.</summary>
public sealed record InvestigationPageInputDto(string Route, string Label);

/// <summary>Starts an investigation, optionally with its first page.</summary>
public sealed record InvestigationCreateRequest(string Question, InvestigationPageInputDto? FirstPage = null);

/// <summary>
/// Revises the question or notes. Null leaves a field unchanged. <paramref name="ExpectedRevision"/>
/// must name the current revision.
/// </summary>
public sealed record InvestigationUpdateRequest(long ExpectedRevision, string? Question = null, string? Notes = null);

/// <summary>Adds one page; refused when the route is already present or the investigation is full.</summary>
public sealed record InvestigationPageAddRequest(long ExpectedRevision, string Route, string Label);

/// <summary>Refusal of an investigation change, with a stable code for clients.</summary>
/// <param name="Code">
/// <c>not_found</c>, <c>stale_revision</c>, <c>revision_required</c>, <c>limit_reached</c>, <c>page_limit_reached</c>,
/// <c>already_present</c>, <c>invalid_question</c> or <c>invalid_page</c>.
/// </param>
public sealed record InvestigationProblemDto(string Code, string Message, long? CurrentRevision = null);

/// <summary>Whether the record behind one page is as it was when the page was added.</summary>
/// <param name="Status">
/// <c>Unchanged</c>, <c>Changed</c>, <c>NoLongerAvailable</c> (not found, or no longer visible to you),
/// <c>NotCheckable</c> (the page shows no recognised record, or no version was captured when it was
/// added) or <c>Unavailable</c> (the source could not be read now; nothing is known).
/// </param>
/// <param name="CurrentFingerprint">The version and state now, only when the record could be read.</param>
public sealed record InvestigationPageFreshnessDto(
    string Route,
    string Status,
    string Detail,
    string? CapturedFingerprint,
    string? CurrentFingerprint);

/// <summary>The change check for every page of one investigation, as of <paramref name="CheckedAt"/>.</summary>
public sealed record InvestigationFreshnessDto(
    string InvestigationId,
    long Revision,
    DateTimeOffset CheckedAt,
    IReadOnlyList<InvestigationPageFreshnessDto> Pages);
