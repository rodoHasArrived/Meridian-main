using Meridian.Contracts.Workstation;

namespace Meridian.Ui.Shared.Services;

public sealed partial class ReportPackWorkflowService
{
    /// <summary>
    /// The newest report-pack records the caller's access context admits, capped after authorization
    /// rather than before it.
    /// <para>
    /// The cap and the filter do not commute, which is the whole reason this exists beside
    /// <see cref="ListRecords"/>. That one takes the newest records across every tenant, so a caller
    /// whose own packs are older than two hundred other tenants' is handed a page containing none of
    /// its own: an explorer reporting nothing while the records are retained, and a drill-in
    /// answering 404 for a record the host still holds. Filtering first costs one ordering pass over
    /// the full set, which <see cref="ListRecords"/> already pays.
    /// </para>
    /// <para>
    /// A null context is the legacy unbound caller and filters nothing, so this matches
    /// <see cref="ListRecords"/> exactly in that case.
    /// </para>
    /// </summary>
    public IReadOnlyList<ReportPackWorkflowRecordDto> ListAccessibleRecords(
        int limit,
        ReportAccessQueryContext? accessContext) =>
        ListAccessibleRecordPage(limit, accessContext).Records;

    /// <summary>
    /// The same records as <see cref="ListAccessibleRecords"/>, with the counts a caller needs to say
    /// that the cap left some out.
    /// </summary>
    internal AccessibleReportPackRecordPage ListAccessibleRecordPage(
        int limit,
        ReportAccessQueryContext? accessContext)
    {
        var retained = OrderedRecordsNewestFirst();
        var accessible = ReportPackRunReadService.FilterWorkflowRecords(retained, accessContext);
        return new AccessibleReportPackRecordPage(
            accessible.Take(Math.Clamp(limit, 1, 200)).ToArray(),
            accessible.Count,
            retained.Length - accessible.Count);
    }

    private ReportPackWorkflowRecordDto[] OrderedRecordsNewestFirst() =>
        _records.Values
            .OrderByDescending(static x => x.UpdatedAt)
            .ThenByDescending(static x => x.Version)
            .ThenBy(static x => x.ReportId)
            .ToArray();
}

/// <summary>
/// Newest accessible report-pack records after the cap. <paramref name="InaccessibleCount"/> covers
/// other scopes and must not be shown to a tenant-bound caller.
/// </summary>
internal sealed record AccessibleReportPackRecordPage(
    IReadOnlyList<ReportPackWorkflowRecordDto> Records,
    int AccessibleCount,
    int InaccessibleCount)
{
    public static AccessibleReportPackRecordPage Empty { get; } = new([], 0, 0);

    /// <summary>Operator-facing text when the cap dropped accessible records; otherwise null.</summary>
    public string? LimitWarning => AccessibleCount > Records.Count
        ? FormattableString.Invariant(
            $"Only the {Records.Count} most recently updated of {AccessibleCount} report packs are included; totals and rows omit the older {AccessibleCount - Records.Count}.")
        : null;
}
