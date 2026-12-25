namespace Meridian.Contracts.Workstation;

/// <summary>
/// The record a page in an investigation shows, when the host can tell from the page's route. Only
/// recognised routes carry one; any other page is kept as a route and is never checked for change.
/// </summary>
/// <param name="RecordType"><c>Instrument</c>, <c>ReconciliationCase</c> or <c>ReportRun</c>.</param>
/// <param name="RecordId">The record's identity within its type.</param>
public sealed record InvestigationRecordReferenceDto(string RecordType, string RecordId);

/// <summary>One page gathered for an investigation: a route to reopen, never a copy of a record.</summary>
/// <param name="Route">In-app path and query, including scope and filters.</param>
/// <param name="Label">The page name the operator saw.</param>
/// <param name="AddedAt">When the page was added.</param>
/// <param name="Record">The record the page shows, when the host recognises one.</param>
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
/// One figure kept with an investigation: the amount as the host read it when it was added, and the
/// address it came from. It is a working note, not a copy of the record, and it is never shared.
/// </summary>
/// <param name="FigureId">Stable for one source address, so the same figure is kept once.</param>
/// <param name="Label">The figure's name at its source.</param>
/// <param name="Source">The amount's address: subject, scope, as-of and revision.</param>
/// <param name="ExactValue">The amount as invariant decimal text.</param>
/// <param name="Currency">The amount's currency.</param>
/// <param name="AddedAt">When the figure was added.</param>
public sealed record InvestigationFigureDto(
    string FigureId,
    string Label,
    AmountPassportIdentityDto Source,
    string ExactValue,
    string Currency,
    DateTimeOffset AddedAt);

/// <summary>
/// One of the signed-in operator's investigations: a question, the pages gathered to answer it, and
/// notes. It is personal working state. It is not a financial record, an approval or shared state,
/// and nothing in it can change a record.
/// </summary>
/// <param name="InvestigationId">The investigation's identity.</param>
/// <param name="Question">The question being investigated.</param>
/// <param name="Notes">The operator's own notes; not a record.</param>
/// <param name="Revision">Increments on every change; changes must name the revision they read.</param>
/// <param name="CreatedAt">When it was started.</param>
/// <param name="UpdatedAt">When it last changed.</param>
/// <param name="Pages">Pages in the order they were added.</param>
/// <param name="Figures">Figures in the order they were added; null or empty when none were.</param>
public sealed record InvestigationDto(
    string InvestigationId,
    string Question,
    string Notes,
    long Revision,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt,
    IReadOnlyList<InvestigationPageDto> Pages,
    IReadOnlyList<InvestigationFigureDto>? Figures = null);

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

/// <summary>
/// Adds one figure by its source address. The host reads the amount itself, under the caller's
/// permissions; the request never states a value.
/// </summary>
public sealed record InvestigationFigureAddRequest(long ExpectedRevision, AmountPassportIdentityDto Source);

/// <summary>Refusal of an investigation change, with a stable code for clients.</summary>
/// <param name="Message">Why the change was refused, in words.</param>
/// <param name="CurrentRevision">The current revision, when the refusal is about a stale one.</param>
/// <param name="Code">
/// <c>not_found</c>, <c>stale_revision</c>, <c>revision_required</c>, <c>limit_reached</c>, <c>page_limit_reached</c>,
/// <c>already_present</c>, <c>invalid_question</c>, <c>invalid_page</c>, <c>figure_limit_reached</c>, <c>invalid_figure</c>
/// or <c>figure_unavailable</c>.
/// </param>
public sealed record InvestigationProblemDto(string Code, string Message, long? CurrentRevision = null);

/// <summary>Whether the record behind one page is as it was when the page was added.</summary>
/// <param name="Status">
/// <c>Unchanged</c>, <c>Changed</c>, <c>NoLongerAvailable</c> (not found, or no longer visible to you),
/// <c>NotCheckable</c> (the page shows no recognised record, or no version was captured when it was
/// added) or <c>Unavailable</c> (the source could not be read now; nothing is known).
/// </param>
/// <param name="Route">The page's route.</param>
/// <param name="Detail">What the check found, in words.</param>
/// <param name="CapturedFingerprint">The version and state captured when the page was added.</param>
/// <param name="CurrentFingerprint">The version and state now, only when the record could be read.</param>
public sealed record InvestigationPageFreshnessDto(
    string Route,
    string Status,
    string Detail,
    string? CapturedFingerprint,
    string? CurrentFingerprint);

/// <summary>What one kept figure is now, compared only within the same currency and scope.</summary>
/// <param name="FigureId">The kept figure.</param>
/// <param name="Status">
/// <c>Unchanged</c>, <c>Changed</c>, <c>NoLongerAvailable</c> (not found, or no longer visible to you),
/// <c>NotCheckable</c> (the two amounts cannot be compared) or <c>Unavailable</c> (the source could not
/// be read now; nothing is known).
/// </param>
/// <param name="Detail">What the check found, in words.</param>
/// <param name="CapturedValue">The amount when the figure was added.</param>
/// <param name="CurrentValue">The amount now, only when it was read and can be compared.</param>
/// <param name="Currency">The currency of both amounts.</param>
/// <param name="CurrentSource">Where the current amount was read, when it was.</param>
public sealed record InvestigationFigureFreshnessDto(
    string FigureId,
    string Status,
    string Detail,
    string CapturedValue,
    string? CurrentValue,
    string Currency,
    AmountPassportIdentityDto? CurrentSource);

/// <summary>The change check for every page and figure of one investigation, as of <paramref name="CheckedAt"/>.</summary>
public sealed record InvestigationFreshnessDto(
    string InvestigationId,
    long Revision,
    DateTimeOffset CheckedAt,
    IReadOnlyList<InvestigationPageFreshnessDto> Pages,
    IReadOnlyList<InvestigationFigureFreshnessDto>? Figures = null);
