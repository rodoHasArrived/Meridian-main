using Meridian.Contracts.Calendars;

namespace Meridian.Contracts.CashFlows.Arrangements;

/// <summary>
/// One recorded amendment in an arrangement's revision history. <paramref name="RecordedOn"/> is
/// when the change became known (the recording date); <see cref="ArrangementAmendment.EffectiveDate"/>
/// is when the new terms start to apply. Both are kept so terms can be reconstructed as they were
/// known on any date, not only as they are known now.
/// </summary>
/// <remarks>
/// <para><c>RevisionId</c>: Caller-assigned identifier; the same identifier submitted twice with identical content is applied once.</para>
/// </remarks>
public sealed record ArrangementRecordedAmendment(string RevisionId, DateOnly RecordedOn, ArrangementAmendment Amendment);

/// <remarks>
/// <para><c>OriginalRecordedOn</c>: When the original terms were recorded; nothing is known before it.</para>
/// <para><c>Amendments</c>: Recorded amendments in recording order (non-decreasing <c>RecordedOn</c>).</para>
/// <para><c>AsRecordedOn</c>: Optional recording date to reconstruct; amendments recorded later are ignored. Absent means the latest revision.</para>
/// <para><c>AsOfDate</c>: Lines on or after this date are shown; defaults to the start date. It cannot follow any amendment's effective date, so every revised line stays in view.</para>
/// <para><c>CurvePins</c>: Governed forward curves for floating resets after the as-of date. Every revision uses the same curves, so differences come from the terms alone.</para>
/// </remarks>
public sealed record FinancialArrangementRevisionHistoryRequest(
    FinancialArrangementDefinition Original,
    DateOnly OriginalRecordedOn,
    IReadOnlyList<ArrangementRecordedAmendment>? Amendments = null,
    DateOnly? AsRecordedOn = null,
    DateTimeOffset? KnowledgeCutoff = null,
    DateOnly? AsOfDate = null,
    IReadOnlyList<CashFlowCurvePin>? CurvePins = null);

/// <summary>
/// One immutable revision of the terms. Revision 0 is the original. <see cref="ChangesFromPrior"/>
/// lists every dated component amount that differs from the previous revision; all of them fall on
/// or after both the effective date and the recording date.
/// </summary>
public sealed record ArrangementRevision(
    int RevisionNumber,
    string RevisionId,
    DateOnly RecordedOn,
    DateOnly? EffectiveDate,
    string? Reason,
    FinancialArrangementDefinition Definition,
    string DefinitionHash,
    ArrangementCashFlowTotals Totals,
    IReadOnlyList<ArrangementCashDelta> ChangesFromPrior,
    bool EffectiveBeforeRecorded);

/// <summary>Which revision last set the amount of one dated cash line in the reconstructed terms.</summary>
public sealed record ArrangementGoverningRevision(
    DateOnly Date,
    ArrangementCashFlowComponent Component,
    string ComponentId,
    decimal Amount,
    int RevisionNumber,
    string RevisionId);

/// <summary>
/// An effective-dated, recording-dated history of hypothetical arrangement terms. It is a calculation
/// over caller-supplied revisions: nothing is stored, applied, posted or settled, and no accounting
/// adjustment follows from any revision.
/// </summary>
public sealed record FinancialArrangementRevisionHistory(
    IReadOnlyList<ArrangementRevision> Revisions,
    DateOnly? AsRecordedOn,
    int? RevisionInForce,
    FinancialArrangementPreview? TermsInForce,
    IReadOnlyList<ArrangementGoverningRevision> GoverningRevisions,
    IReadOnlyList<ArrangementDiagnostic> Diagnostics,
    string Methodology,
    string AccountingImpact)
{
    public bool IsHypothetical => true;
    public bool IsApplied => false;
    public bool IsPostable => false;
    public bool GrantsTransactionAuthority => false;
    public bool IsComplete => TermsInForce is not null
        && Diagnostics.All(d => d.Severity is not (ArrangementDiagnosticSeverity.Error or ArrangementDiagnosticSeverity.Unsupported));
}

/// <summary>
/// Builds a revision history by applying recorded amendments one at a time through
/// <see cref="FinancialArrangementAnalysis.PreviewAmendment"/>, so each revision obeys the same
/// supported-amendment rules (fixed-rate revisions, spread steps, commitment cancellations, dated
/// fee, floor and cap steps, maturity changes, no change before the effective date). It adds the recording dimension: an amendment may not change cash dated before
/// it was recorded, and the terms in force can be reconstructed as known on any recording date.
/// </summary>
public static class FinancialArrangementRevisions
{
    public const int MaxAmendments = 50;
    public const string OriginalRevisionId = "original";
    public const string MethodVersion = "financial-arrangement-revision-history-v1";

    public const string Methodology =
        "Revision 0 is the original definition. Each recorded amendment is applied, in recording order, to the revision before it "
        + "through the amendment preview: a rate change becomes a dated contractual rate revision, a spread change a dated spread step, "
        + "a cancellation a dated commitment reduction, and a fee, floor or cap change a dated step. A maturity change to "
        + "amortizing repayment states how remaining principal is repaid. An amendment is refused when it changes cash dated before its effective date or before its recording date. "
        + "Terms as recorded on a date use only amendments recorded on or before that date; later amendments are not visible. "
        + "Each revision is calculated from the same as-of date (the start date unless another is stated) with installed calendars and the same pinned forward curves, if any.";

    public static FinancialArrangementRevisionHistory Reconstruct(FinancialArrangementRevisionHistoryRequest request,
        IBusinessDayCalendarSource? calendars = null, IReadOnlyList<CashFlowCurveSnapshot>? curves = null)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(request.Original);
        var diagnostics = new List<ArrangementDiagnostic>();
        var revisions = new List<ArrangementRevision>();
        void Add(string code, ArrangementDiagnosticSeverity severity, string field, string message) => diagnostics.Add(new(code, severity, field, message));
        FinancialArrangementRevisionHistory Result(int? inForce, FinancialArrangementPreview? terms, IReadOnlyList<ArrangementGoverningRevision> governing)
            => new(revisions, request.AsRecordedOn, inForce, terms, governing, diagnostics, Methodology, FinancialArrangementAnalysis.AmendmentAccountingImpact);

        var amendments = request.Amendments ?? [];
        if (amendments.Count > MaxAmendments)
        {
            Add("TooManyRevisions", ArrangementDiagnosticSeverity.Error, "amendments", $"At most {MaxAmendments} recorded amendments are reconstructed at once.");
            return Result(null, null, []);
        }

        var original = request.Original;
        var originalPreview = FinancialArrangementBuilder.Preview(
            new(original, request.AsOfDate ?? original.StartDate, request.KnowledgeCutoff, CurvePins: request.CurvePins), calendars, curves);
        if (!originalPreview.IsCalculated || originalPreview.Totals is null)
        {
            Add("OriginalNotCalculated", ArrangementDiagnosticSeverity.Error, "original", "The original arrangement must be valid and calculable before its history can be reconstructed.");
            diagnostics.AddRange(originalPreview.Diagnostics.Where(d => d.Severity is ArrangementDiagnosticSeverity.Error or ArrangementDiagnosticSeverity.Unsupported));
            return Result(null, null, []);
        }
        revisions.Add(new(0, OriginalRevisionId, request.OriginalRecordedOn, null, null, original, originalPreview.DefinitionHash,
            originalPreview.Totals, [], false));
        var previews = new List<FinancialArrangementPreview> { originalPreview };

        var seen = new Dictionary<string, ArrangementRecordedAmendment>(StringComparer.Ordinal);
        var lastRecorded = request.OriginalRecordedOn;
        for (var i = 0; i < amendments.Count; i++)
        {
            var field = $"amendments[{i}]";
            var recorded = amendments[i];
            if (recorded?.Amendment is null || string.IsNullOrWhiteSpace(recorded.RevisionId))
            {
                Add("RevisionIncomplete", ArrangementDiagnosticSeverity.Error, field, "Each recorded amendment needs a revision identifier, a recording date and the amendment terms.");
                return Result(null, null, []);
            }
            var id = recorded.RevisionId.Trim();
            if (string.Equals(id, OriginalRevisionId, StringComparison.Ordinal))
            {
                Add("RevisionIdConflict", ArrangementDiagnosticSeverity.Error, $"{field}.revisionId", $"'{OriginalRevisionId}' names revision 0 and cannot identify an amendment.");
                return Result(null, null, []);
            }
            if (seen.TryGetValue(id, out var prior))
            {
                if (prior.RecordedOn == recorded.RecordedOn && prior.Amendment.SameTermsAs(recorded.Amendment))
                {
                    Add("DuplicateRevisionIgnored", ArrangementDiagnosticSeverity.Info, field, $"Revision '{id}' was already applied with identical content; it has no further effect.");
                    continue;
                }
                Add("RevisionIdConflict", ArrangementDiagnosticSeverity.Error, $"{field}.revisionId",
                    $"Revision '{id}' is already used for different terms; a revision identifier names exactly one change.");
                return Result(null, null, []);
            }
            if (recorded.RecordedOn < lastRecorded)
            {
                Add("RevisionsOutOfRecordingOrder", ArrangementDiagnosticSeverity.Error, $"{field}.recordedOn",
                    "Amendments are listed in the order they were recorded, and none is recorded before the original.");
                return Result(null, null, []);
            }

            var current = revisions[^1];
            var preview = FinancialArrangementAnalysis.PreviewAmendment(
                new(current.Definition, recorded.Amendment, request.KnowledgeCutoff, request.AsOfDate, request.CurvePins), calendars, curves);
            // The amended terms' own reasons are included: "could not be calculated" alone names nothing to correct.
            var refused = preview.Diagnostics.Concat(preview.Amended?.Diagnostics ?? [])
                .Where(d => d.Severity is ArrangementDiagnosticSeverity.Error or ArrangementDiagnosticSeverity.Unsupported).ToArray();
            if (refused.Length > 0 || preview.Amended is not { IsCalculated: true, Totals: not null } amended)
            {
                Add("RevisionRefused", ArrangementDiagnosticSeverity.Error, field, $"Revision '{id}' could not be applied to revision {current.RevisionNumber}; see the diagnostics.");
                diagnostics.AddRange(refused.Select(d => d with { Field = $"{field}.{d.Field}" }));
                return Result(null, null, []);
            }
            var restated = preview.Deltas.Where(d => d.Date < recorded.RecordedOn).ToArray();
            if (restated.Length > 0)
            {
                Add("AmendmentRestatesRecordedCash", ArrangementDiagnosticSeverity.Error, field,
                    $"Revision '{id}' would change cash dated {restated[0].Date:yyyy-MM-dd}, before it was recorded on {recorded.RecordedOn:yyyy-MM-dd}. "
                    + "Obligations already due when an amendment is recorded are not restated.");
                return Result(null, null, []);
            }
            var backdated = recorded.Amendment.EffectiveDate < recorded.RecordedOn;
            if (backdated)
                Add("EffectiveBeforeRecorded", ArrangementDiagnosticSeverity.Warning, field,
                    $"Revision '{id}' takes effect {recorded.Amendment.EffectiveDate:yyyy-MM-dd}, before it was recorded. No cash due before recording changes, "
                    + "but interest accruing from the effective date is restated; any accounting consequence is not determined here.");

            revisions.Add(new(revisions.Count, id, recorded.RecordedOn, recorded.Amendment.EffectiveDate, recorded.Amendment.Reason.Trim(),
                amended.Definition, amended.DefinitionHash, amended.Totals, preview.Deltas, backdated));
            previews.Add(amended);
            seen[id] = recorded with { RevisionId = id };
            lastRecorded = recorded.RecordedOn;
        }

        var inForce = revisions.Count - 1;
        if (request.AsRecordedOn is { } asRecorded)
        {
            if (asRecorded < request.OriginalRecordedOn)
            {
                Add("NotRecordedYet", ArrangementDiagnosticSeverity.Error, "asRecordedOn",
                    $"No terms were recorded on or before {asRecorded:yyyy-MM-dd}; the original was recorded on {request.OriginalRecordedOn:yyyy-MM-dd}.");
                return Result(null, null, []);
            }
            inForce = revisions.FindLastIndex(r => r.RecordedOn <= asRecorded);
        }

        return Result(inForce, previews[inForce], Governing(revisions, previews, inForce));
    }

    /// <summary>
    /// Attributes each cash line of the terms in force to the latest revision (up to and including the
    /// one in force) that changed that fee, interest or principal amount on that date; otherwise to the original.
    /// </summary>
    private static IReadOnlyList<ArrangementGoverningRevision> Governing(IReadOnlyList<ArrangementRevision> revisions,
        IReadOnlyList<FinancialArrangementPreview> previews, int inForce)
        => previews[inForce].CashFlows.Select(line =>
        {
            var owner = revisions[0];
            for (var r = inForce; r >= 1; r--)
            {
                if (Amount(previews[r], line) != Amount(previews[r - 1], line))
                {
                    owner = revisions[r];
                    break;
                }
            }
            return new ArrangementGoverningRevision(line.Date, line.Component, line.ComponentId, line.Amount, owner.RevisionNumber, owner.RevisionId);
        }).ToArray();

    /// <summary>One component's total on a date. Matched by identifier too, so one changed fee does not claim another paid that day.</summary>
    private static decimal Amount(FinancialArrangementPreview preview, ArrangementCashFlowLine line)
        => preview.CashFlows.Where(l => l.Date == line.Date && l.Component == line.Component && l.ComponentId == line.ComponentId).Sum(l => l.Amount);
}
