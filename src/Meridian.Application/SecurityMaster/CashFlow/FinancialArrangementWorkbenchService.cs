using Meridian.Contracts.Calendars;
using Meridian.Contracts.CashFlows;
using Meridian.Contracts.CashFlows.Arrangements;
using Meridian.Contracts.SecurityMaster;
using Meridian.FinancialOperations.Ledger;
using Meridian.Instruments.FixedIncome;

namespace Meridian.Application.SecurityMaster.CashFlow;

/// <summary>Calculates hypothetical builder arrangements against the host's governed calendars and curves.</summary>
public interface IFinancialArrangementWorkbenchService
{
    IReadOnlyList<FinancialArrangementTemplateDescriptor> ListTemplates();
    Task<FinancialArrangementPreview> PreviewAsync(FinancialArrangementPreviewRequest request, CancellationToken ct = default);
    Task<FinancialArrangementComparison> CompareAsync(FinancialArrangementComparisonRequest request, CancellationToken ct = default);
    Task<FinancialArrangementAmendmentPreview> PreviewAmendmentAsync(FinancialArrangementAmendmentRequest request, CancellationToken ct = default);
    Task<FinancialArrangementRevisionHistory> ReconstructRevisionsAsync(FinancialArrangementRevisionHistoryRequest request, CancellationToken ct = default);
    Task<string> ExportEvidenceAsync(FinancialArrangementPreviewRequest request, CancellationToken ct = default);
    Task<string> ExportEvidenceAsync(FinancialArrangementPreviewRequest request, FinancialArrangementEvidenceScenarioSelection? scenarios, CancellationToken ct = default);
    FinancialArrangementEvidenceReplay ReplayEvidence(string packageJson, CancellationToken ct = default);
    Task<FinancialArrangementPeriodComparison> ComparePeriodsAsync(FinancialArrangementComparisonRequest request, CancellationToken ct = default);
    Task<FinancialArrangementObligationLadder> BuildObligationLadderAsync(FinancialArrangementObligationLadderRequest request, CancellationToken ct = default);
    FinancialArrangementCallScenarios CallScenarios(ArrangementCallScenarioRequest request, CancellationToken ct = default);
    Task<FinancialArrangementFixingInventory> FixingRequirementsAsync(FinancialArrangementPreviewRequest request, CancellationToken ct = default);
    Task<FinancialArrangementPrepaymentScenario> PrepaymentScenarioAsync(ArrangementPrepaymentScenarioRequest request, CancellationToken ct = default);
    Task<FinancialArrangementBreakEven> BreakEvenAsync(FinancialArrangementBreakEvenRequest request, CancellationToken ct = default);
    FinancialArrangementPutScenarios PutScenarios(ArrangementPutScenarioRequest request, CancellationToken ct = default);
    Task<FinancialArrangementRateShiftGrid> RateShiftGridAsync(FinancialArrangementRateShiftRequest request, CancellationToken ct = default);
    Task<string> ExportStudyAsync(ArrangementStudyRequest request, CancellationToken ct = default);
    Task<string> ExportValuationAsync(ArrangementValuationRequest request, CancellationToken ct = default);
    string ReplayValuation(string packageJson, CancellationToken ct = default);
    Task<ArrangementInterimResult> InterimAsync(ArrangementInterimRequest request, CancellationToken ct = default);
    Task<ArrangementValuation> ValueAsync(ArrangementValuationRequest request, CancellationToken ct = default);
    Task<ArrangementPortfolioRisk> RiskAsync(ArrangementRiskRequest request, CancellationToken ct = default);
    ArrangementAccountingPreview PreviewAccounting(ArrangementAccountingRequest request, CancellationToken ct = default);
}

/// <summary>
/// Thin host adapter over <see cref="FinancialArrangementBuilder"/>: it resolves the declared
/// business-day calendars and the pinned forward curves (under the same as-of, knowledge-cutoff and
/// currency rules as the Security Master projection preview) and nothing else. It holds no state and
/// writes nothing — no security, loan, run, ledger or cash record is created by any call.
/// </summary>
public sealed partial class FinancialArrangementWorkbenchService(
    IBusinessDayCalendarSource? calendars = null,
    ISecurityCurveStore? curveStore = null) : IFinancialArrangementWorkbenchService
{
    public IReadOnlyList<FinancialArrangementTemplateDescriptor> ListTemplates() => FinancialArrangementTemplates.All;

    public async Task<FinancialArrangementPreview> PreviewAsync(FinancialArrangementPreviewRequest request, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(request.Definition);
        ct.ThrowIfCancellationRequested();
        var asOf = request.AsOfDate ?? request.Definition.StartDate;
        var (curves, issues) = await ResolveCurvesAsync(request.CurvePins, request.Definition.Currency, asOf, request.KnowledgeCutoff, ct).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        var preview = FinancialArrangementBuilder.Preview(request, calendars, curves);
        return issues.Count == 0 ? preview : preview with { Diagnostics = [.. issues, .. preview.Diagnostics] };
    }

    public async Task<FinancialArrangementComparison> CompareAsync(FinancialArrangementComparisonRequest request, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        var alternatives = request.Alternatives ?? [];
        var asOf = request.AsOfDate ?? (alternatives.Count > 0 && alternatives.All(a => a is not null) ? alternatives.Min(a => a.StartDate) : default);
        var currency = alternatives.FirstOrDefault(a => a is not null)?.Currency ?? "";
        var (curves, issues) = await ResolveCurvesAsync(request.CurvePins, currency, asOf, request.KnowledgeCutoff, ct).ConfigureAwait(false);
        var comparison = FinancialArrangementAnalysis.Compare(request, calendars, curves);
        return issues.Count == 0 ? comparison : comparison with { Diagnostics = [.. issues, .. comparison.Diagnostics] };
    }

    /// <summary>The comparison explained date by date; it resolves curves exactly as <see cref="CompareAsync"/> does.</summary>
    public async Task<FinancialArrangementPeriodComparison> ComparePeriodsAsync(FinancialArrangementComparisonRequest request, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        var alternatives = request.Alternatives ?? [];
        var asOf = request.AsOfDate ?? (alternatives.Count > 0 && alternatives.All(a => a is not null) ? alternatives.Min(a => a.StartDate) : default);
        var currency = alternatives.FirstOrDefault(a => a is not null)?.Currency ?? "";
        var (curves, issues) = await ResolveCurvesAsync(request.CurvePins, currency, asOf, request.KnowledgeCutoff, ct).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        var result = FinancialArrangementObligations.ComparePeriods(request, calendars, curves);
        return issues.Count == 0 ? result : result with { Diagnostics = [.. issues, .. result.Diagnostics] };
    }

    /// <summary>
    /// Several arrangements on one dated ladder. Pins are resolved once without a currency filter;
    /// each arrangement then receives only the pinned curves in its own currency.
    /// </summary>
    public async Task<FinancialArrangementObligationLadder> BuildObligationLadderAsync(FinancialArrangementObligationLadderRequest request, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (request.AsOfDate is not { } asOf)
            return FinancialArrangementObligations.Ladder(request, calendars);
        var (curves, issues) = await ResolveCurvesAsync(request.CurvePins, null, asOf, request.KnowledgeCutoff, ct).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        var ladder = FinancialArrangementObligations.Ladder(request, calendars, curves);
        return issues.Count == 0 ? ladder : ladder with { Diagnostics = [.. issues, .. ladder.Diagnostics] };
    }

    /// <summary>One amendment beside the unchanged original, with curves resolved exactly as the preview resolves them; nothing is applied.</summary>
    public async Task<FinancialArrangementAmendmentPreview> PreviewAmendmentAsync(FinancialArrangementAmendmentRequest request, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(request.Original);
        ct.ThrowIfCancellationRequested();
        var (curves, issues) = await ResolveCurvesAsync(request.CurvePins, request.Original.Currency, request.AsOfDate ?? request.Original.StartDate,
            request.KnowledgeCutoff, ct).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        var preview = FinancialArrangementAnalysis.PreviewAmendment(request, calendars, curves);
        return issues.Count == 0 ? preview : preview with { Diagnostics = [.. issues, .. preview.Diagnostics] };
    }

    /// <summary>Recorded amendments applied in order against the installed calendars and one set of resolved curves; nothing is stored or applied.</summary>
    public async Task<FinancialArrangementRevisionHistory> ReconstructRevisionsAsync(FinancialArrangementRevisionHistoryRequest request, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(request.Original);
        ct.ThrowIfCancellationRequested();
        var (curves, issues) = await ResolveCurvesAsync(request.CurvePins, request.Original.Currency, request.AsOfDate ?? request.Original.StartDate,
            request.KnowledgeCutoff, ct).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        var history = FinancialArrangementRevisions.Reconstruct(request, calendars, curves);
        return issues.Count == 0 ? history : history with { Diagnostics = [.. issues, .. history.Diagnostics] };
    }

    /// <summary>
    /// Calculates once against the installed dependencies and returns a complete, user-held evidence
    /// packet. The caller may save these bytes; no authoritative record or server draft is created.
    /// </summary>
    public Task<string> ExportEvidenceAsync(FinancialArrangementPreviewRequest request, CancellationToken ct = default)
        => ExportEvidenceAsync(request, null, ct);

    /// <summary>
    /// As <see cref="ExportEvidenceAsync(FinancialArrangementPreviewRequest, CancellationToken)"/>, also retaining the
    /// selected hypothetical call or prepayment scenarios. Each is calculated once against the same installed
    /// calendars and resolved curves as the preview, then must reproduce from the packet's retained snapshots
    /// before the bytes are returned. A refused or partial scenario refuses the whole export.
    /// </summary>
    public async Task<string> ExportEvidenceAsync(FinancialArrangementPreviewRequest request,
        FinancialArrangementEvidenceScenarioSelection? scenarios, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(request.Definition);
        ct.ThrowIfCancellationRequested();
        var asOf = request.AsOfDate ?? request.Definition.StartDate;
        var (curves, issues) = await ResolveCurvesAsync(request.CurvePins, request.Definition.Currency, asOf, request.KnowledgeCutoff, ct).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        var preview = FinancialArrangementBuilder.Preview(request, calendars, curves);
        if (issues.Count > 0)
            preview = preview with { Diagnostics = [.. issues, .. preview.Diagnostics] };
        var retained = scenarios is null || !preview.IsCalculated
            ? null
            : FinancialArrangementEvidence.CalculateScenarios(request, preview, scenarios, calendars, curves);
        ct.ThrowIfCancellationRequested();
        return FinancialArrangementEvidence.Export(request, preview, scenarios: retained);
    }

    /// <summary>
    /// Reproduces the complete arrangement from its packet. Installed calendars and the curve store
    /// are deliberately absent from this call; neither current terms nor current observations replace
    /// the retained inputs. A matching result is not source authentication or financial authority.
    /// </summary>
    public FinancialArrangementEvidenceReplay ReplayEvidence(string packageJson, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        var result = FinancialArrangementEvidence.Replay(packageJson);
        ct.ThrowIfCancellationRequested();
        return result;
    }

    /// <summary>
    /// The to-maturity projection beside each hypothetical call, against installed calendars. Calls are
    /// fixed-rate only, so no curve is resolved. Nothing is exercised, recorded or valued.
    /// </summary>
    public FinancialArrangementCallScenarios CallScenarios(ArrangementCallScenarioRequest request, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ct.ThrowIfCancellationRequested();
        return FinancialArrangementScenarios.CallScenarios(request, calendars);
    }

    /// <summary>
    /// The reference-rate observations a floating arrangement needs, using the same curve resolution
    /// (as-of, knowledge cutoff and currency rules) as the preview.
    /// </summary>
    public async Task<FinancialArrangementFixingInventory> FixingRequirementsAsync(FinancialArrangementPreviewRequest request, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(request.Definition);
        ct.ThrowIfCancellationRequested();
        var asOf = request.AsOfDate ?? request.Definition.StartDate;
        var (curves, issues) = await ResolveCurvesAsync(request.CurvePins, request.Definition.Currency, asOf, request.KnowledgeCutoff, ct).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        var inventory = FinancialArrangementScenarios.FixingRequirements(request, calendars, curves);
        return issues.Count == 0 ? inventory : inventory with { Diagnostics = [.. issues, .. inventory.Diagnostics] };
    }

    /// <summary>
    /// The contractual projection beside the same arrangement under stated hypothetical prepayments,
    /// with curves resolved exactly as the preview resolves them. Nothing is prepaid, recorded or posted.
    /// </summary>
    public async Task<FinancialArrangementPrepaymentScenario> PrepaymentScenarioAsync(ArrangementPrepaymentScenarioRequest request, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(request.Definition);
        ct.ThrowIfCancellationRequested();
        var asOf = request.AsOfDate ?? request.Definition.StartDate;
        var (curves, issues) = await ResolveCurvesAsync(request.CurvePins, request.Definition.Currency, asOf, request.KnowledgeCutoff, ct).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        var scenario = FinancialArrangementPrepayments.Scenario(request, calendars, curves);
        return issues.Count == 0 ? scenario : scenario with { Diagnostics = [.. issues, .. scenario.Diagnostics] };
    }

    /// <summary>
    /// Solves one alternative term against a baseline, with curves resolved as the comparison resolves
    /// them (common start date, the arrangements' currency). Nothing is offered, recorded or priced.
    /// </summary>
    public async Task<FinancialArrangementBreakEven> BreakEvenAsync(FinancialArrangementBreakEvenRequest request, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ct.ThrowIfCancellationRequested();
        if (request.Baseline is null || request.Alternative is null)
            return FinancialArrangementBreakEvenSolver.Solve(request, calendars);
        var (curves, issues) = await ResolveCurvesAsync(request.CurvePins, request.Alternative.Currency, request.Baseline.StartDate,
            request.KnowledgeCutoff, ct).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        var result = FinancialArrangementBreakEvenSolver.Solve(request, calendars, curves);
        return issues.Count == 0 ? result : result with { Diagnostics = [.. issues, .. result.Diagnostics] };
    }

    /// <summary>
    /// The to-maturity projection beside each hypothetical holder put, against installed calendars. Puts
    /// are fixed-rate bullet terms, so no curve is resolved. Nothing is exercised, recorded or valued.
    /// </summary>
    public FinancialArrangementPutScenarios PutScenarios(ArrangementPutScenarioRequest request, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ct.ThrowIfCancellationRequested();
        return FinancialArrangementScenarios.PutScenarios(request, calendars);
    }

    /// <summary>
    /// A floating arrangement under the engine's parallel reference-rate shifts, with pinned curves
    /// resolved exactly as the preview resolves them. Nothing is recorded, hedged or posted.
    /// </summary>
    public async Task<FinancialArrangementRateShiftGrid> RateShiftGridAsync(FinancialArrangementRateShiftRequest request, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(request.Definition);
        ct.ThrowIfCancellationRequested();
        var asOf = request.AsOfDate ?? request.Definition.StartDate;
        var (curves, issues) = await ResolveCurvesAsync(request.CurvePins, request.Definition.Currency, asOf, request.KnowledgeCutoff, ct).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        var grid = FinancialArrangementRateShifts.Grid(request, calendars, curves);
        return issues.Count == 0 ? grid : grid with { Diagnostics = [.. issues, .. grid.Diagnostics] };
    }

    public async Task<ArrangementInterimResult> InterimAsync(ArrangementInterimRequest request, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        if (request.Request.CurvePins is { Count: > 0 })
            throw new ArgumentException("Interim fixed cash interest does not use curve pins.");
        var preview = await PreviewAsync(request.Request, ct).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        return FinancialArrangementInterim.Calculate(preview, request.Date, calendars);
    }

    public async Task<string> ExportStudyAsync(ArrangementStudyRequest request, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        FinancialArrangementEvidence.ValidateStudyRequest(request);
        var asOf = request.History?.AsOfDate ?? request.History?.Original.StartDate ?? request.Ladder?.AsOfDate
            ?? throw new ArgumentException("A study requires an as-of date.");
        var (curves, issues) = await ResolveCurvesAsync(request.History?.CurvePins ?? request.Ladder?.CurvePins,
            request.History?.Original.Currency, asOf, request.History?.KnowledgeCutoff ?? request.Ladder?.KnowledgeCutoff, ct).ConfigureAwait(false);
        if (issues.Count != 0)
            throw new ArgumentException(issues[0].Message);
        return FinancialArrangementEvidence.ExportStudy(request, calendars, curves, ct);
    }

    /// <summary>
    /// A discounted value and its sensitivities on pinned curves, resolved under the preview's as-of and
    /// knowledge-cutoff rules. Nothing is marked, approved or posted.
    /// </summary>
    public async Task<ArrangementValuation> ValueAsync(ArrangementValuationRequest request, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(request.Definition);
        ArgumentNullException.ThrowIfNull(request.Basis);
        ct.ThrowIfCancellationRequested();
        var pins = (request.CurvePins ?? []).Append(request.Basis.DiscountCurve).ToArray();
        var (curves, issues) = await ResolveCurvesAsync(pins, request.Definition.Currency, request.ValuationDate, request.KnowledgeCutoff, ct).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        var valuation = ArrangementValuationEngine.Value(request, calendars, curves);
        return issues.Count == 0 ? valuation : valuation with { Diagnostics = [.. issues, .. valuation.Diagnostics] };
    }

    /// <summary>Each arrangement valued on its own basis, then added by currency. Nothing is netted across currencies.</summary>
    public async Task<ArrangementPortfolioRisk> RiskAsync(ArrangementRiskRequest request, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        var items = new List<(ArrangementPerspective, ArrangementValuation)>();
        foreach (var item in (request.Arrangements ?? []).Take(ArrangementValuationEngine.MaxArrangements + 1))
            items.Add((item.Definition.Perspective, await ValueAsync(item, ct).ConfigureAwait(false)));
        return ArrangementValuationEngine.Portfolio(items);
    }

    /// <summary>An amortized-cost schedule under the caller's stated elections. No policy is resolved and nothing is posted.</summary>
    public ArrangementAccountingPreview PreviewAccounting(ArrangementAccountingRequest request, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        return ArrangementAmortizedCostPreview.Build(request, calendars);
    }

    private async Task<(IReadOnlyList<CashFlowCurveSnapshot> Curves, IReadOnlyList<ArrangementDiagnostic> Issues)> ResolveCurvesAsync(
        IReadOnlyList<CashFlowCurvePin>? pins, string? currency, DateOnly asOf, DateTimeOffset? cutoff, CancellationToken ct)
    {
        var curves = new List<CashFlowCurveSnapshot>();
        var issues = new List<ArrangementDiagnostic>();
        if (pins is not { Count: > 0 })
            return (curves, issues);
        if (curveStore is null)
        {
            issues.Add(new("CurveStoreUnavailable", ArrangementDiagnosticSeverity.Error, "curvePins", "No curve store is configured, so pinned curves cannot be resolved."));
            return (curves, issues);
        }
        var knowledgeCutoff = cutoff ?? new DateTimeOffset(asOf.ToDateTime(TimeOnly.MaxValue), TimeSpan.Zero);
        foreach (var pin in pins)
        {
            if (pin is null || pin.CurveId == Guid.Empty || pin.CurveVersionId == Guid.Empty)
            {
                issues.Add(new("CurvePinInvalid", ArrangementDiagnosticSeverity.Error, "curvePins", "Curve pins require a curve id and an immutable version id."));
                continue;
            }
            var definition = await curveStore.GetDefinitionAsync(pin.CurveId, ct).ConfigureAwait(false);
            var version = await curveStore.GetVersionByIdAsync(pin.CurveId, pin.CurveVersionId, ct).ConfigureAwait(false);
            if (definition is null || version is null)
                issues.Add(new("PinnedCurveUnavailable", ArrangementDiagnosticSeverity.Error, "curvePins", $"Pinned curve {pin.BenchmarkKey} or its version is unavailable."));
            else if (version.AsOf > asOf || version.RecordedAt > knowledgeCutoff)
                issues.Add(new("CurveOutsideCutoff", ArrangementDiagnosticSeverity.Error, "curvePins", $"Pinned curve {pin.BenchmarkKey} is after the as-of date or knowledge cutoff; future observations are never used."));
            else if (currency is not null && !string.Equals(definition.Currency, currency, StringComparison.OrdinalIgnoreCase))
                issues.Add(new("CurveCurrencyMismatch", ArrangementDiagnosticSeverity.Error, "curvePins", $"Pinned curve {pin.BenchmarkKey} is not in the arrangement currency."));
            else
                curves.Add(new(definition, version));
        }
        return (curves.DistinctBy(c => c.Version.CurveVersionId).ToArray(), issues);
    }
}
