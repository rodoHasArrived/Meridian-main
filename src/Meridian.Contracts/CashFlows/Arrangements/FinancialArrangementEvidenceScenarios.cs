using Meridian.Contracts.Calendars;
using Meridian.Contracts.SecurityMaster;

namespace Meridian.Contracts.CashFlows.Arrangements;

/// <summary>
/// The call-scenario inputs retained with arrangement evidence. The definition, as-of date and knowledge
/// cutoff are the packet's own, so a retained scenario can never describe different terms.
/// </summary>
/// <remarks>
/// <para><c>ExerciseDates</c>: Optional subset of eligible call dates; omitted means every eligible date.</para>
/// <para><c>DiscountRate</c>: Optional single annual-compounded analytical discount rate in <paramref name="DiscountRateUnit"/>.</para>
/// </remarks>
public sealed record ArrangementEvidenceCallSelection(
    IReadOnlyList<DateOnly>? ExerciseDates = null,
    decimal? DiscountRate = null,
    ArrangementRateUnit? DiscountRateUnit = null);

/// <summary>
/// The prepayment-scenario inputs retained with arrangement evidence. <paramref name="Application"/> is
/// required: the agreement's election is never defaulted. Rate scenario and curve pins are the packet's.
/// </summary>
public sealed record ArrangementEvidencePrepaymentSelection(
    IReadOnlyList<ArrangementPrepaymentElection> Prepayments,
    ArrangementPrepaymentApplication Application,
    decimal? DiscountRate = null,
    ArrangementRateUnit? DiscountRateUnit = null);

/// <summary>Which hypothetical scenarios to calculate and retain beside the base preview. At least one is required.</summary>
public sealed record FinancialArrangementEvidenceScenarioSelection(
    ArrangementEvidenceCallSelection? Calls = null,
    ArrangementEvidencePrepaymentSelection? Prepayment = null);

/// <summary>
/// Hypothetical scenarios retained with their exact inputs. Each result is recalculated on replay from the
/// packet's definition and retained calendars and curves, and its base case must be the packet's preview.
/// Nothing here is a confirmed redemption, a confirmed prepayment, option value, fair value or a posting.
/// </summary>
public sealed record FinancialArrangementEvidenceScenarios(
    ArrangementEvidenceCallSelection? CallSelection,
    FinancialArrangementCallScenarios? Calls,
    ArrangementEvidencePrepaymentSelection? PrepaymentSelection,
    FinancialArrangementPrepaymentScenario? Prepayment)
{
    public bool IsHypothetical => true;
    public bool IsPostable => false;
    public bool GrantsTransactionAuthority => false;
}

public static partial class FinancialArrangementEvidence
{
    /// <summary>Packets that also retain hypothetical call or prepayment scenarios.</summary>
    public const int ScenarioSchemaVersion = 2;

    /// <summary>
    /// Calculates the selected scenarios against the supplied dependencies (the host's installed calendars
    /// and resolved curves at export, or the packet's retained snapshots at replay). Every selected
    /// scenario must calculate completely and share the base preview's engine output; otherwise the
    /// selection is refused rather than retained partially.
    /// </summary>
    /// <exception cref="ArgumentException">A selected scenario is refused, incomplete or inconsistent with the base preview.</exception>
    public static FinancialArrangementEvidenceScenarios CalculateScenarios(
        FinancialArrangementPreviewRequest request,
        FinancialArrangementPreview preview,
        FinancialArrangementEvidenceScenarioSelection selection,
        IBusinessDayCalendarSource? calendars = null,
        IReadOnlyList<CashFlowCurveSnapshot>? curves = null)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(request.Definition);
        ArgumentNullException.ThrowIfNull(preview);
        ArgumentNullException.ThrowIfNull(selection);
        Require(selection.Calls is not null || selection.Prepayment is not null, "Select a call or prepayment scenario to retain.");
        var baseOutput = preview.EngineResult?.Evidence.OutputHash;
        Require(preview.IsCalculated && baseOutput is not null, "Scenarios are retained only beside a calculated preview.");

        FinancialArrangementCallScenarios? calls = null;
        if (selection.Calls is { } callSelection)
        {
            Require(callSelection.ExerciseDates is not { Count: > FinancialArrangementScenarios.MaxCallScenarios },
                $"At most {FinancialArrangementScenarios.MaxCallScenarios} call dates are retained.");
            Require(callSelection.ExerciseDates is not { Count: 0 },
                "An empty exercise-date list is ambiguous; omit it to retain every eligible call date.");
            // Call scenarios run without forward curves under the base rate scenario. The retained base must
            // be that same projection, which the output-hash check below establishes.
            calls = FinancialArrangementScenarios.CallScenarios(new ArrangementCallScenarioRequest(request.Definition,
                request.AsOfDate, request.KnowledgeCutoff, callSelection.ExerciseDates, callSelection.DiscountRate,
                callSelection.DiscountRateUnit), calendars);
            RequireNoBlocking(calls.Diagnostics, "The call scenarios");
            Require(calls.ToMaturity is not null && calls.Calls.Count > 0, "No hypothetical call could be calculated, so none is retained.");
            // A truncated or partly calculated set is still a partial answer: retain the complete set or nothing.
            var partial = calls.Diagnostics.FirstOrDefault(d => d.Code is "CallScenariosTruncated" or "CallScenarioNotCalculated");
            Require(partial is null, $"The call scenarios cannot be retained partially: {partial?.Code}: {partial?.Message}");
            Require(string.Equals(calls.ToMaturity.EngineOutputHash, baseOutput, StringComparison.Ordinal)
                && SameProjection(calls.ToMaturity.Totals, calls.ToMaturity.CashFlows, preview),
                "The call scenarios' to-maturity case differs from the retained preview (call scenarios use no forward curve).");
        }

        FinancialArrangementPrepaymentScenario? prepayment = null;
        if (selection.Prepayment is { } prepaymentSelection)
        {
            Require(prepaymentSelection.Prepayments is not null && Enum.IsDefined(prepaymentSelection.Application),
                "A retained prepayment scenario needs its dated amounts and an explicit application election.");
            prepayment = FinancialArrangementPrepayments.Scenario(new ArrangementPrepaymentScenarioRequest(request.Definition,
                prepaymentSelection.Prepayments, prepaymentSelection.Application, request.AsOfDate, request.KnowledgeCutoff,
                prepaymentSelection.DiscountRate, prepaymentSelection.DiscountRateUnit, request.RateScenario, request.CurvePins),
                calendars, curves);
            RequireNoBlocking(prepayment.Diagnostics, "The prepayment scenario");
            Require(prepayment.IsCalculated, "The prepayment scenario was not calculated, so it is not retained.");
            Require(string.Equals(prepayment.Contractual!.EngineOutputHash, baseOutput, StringComparison.Ordinal)
                && SameProjection(prepayment.Contractual.Totals, prepayment.Contractual.CashFlows, preview),
                "The prepayment scenario's contractual case differs from the retained preview.");
        }

        return new(selection.Calls, calls, selection.Prepayment, prepayment);
    }

    /// <summary>The scenario's base case must be the retained preview line for line, fees included, not only its engine output.</summary>
    private static bool SameProjection(ArrangementCashFlowTotals totals, IReadOnlyList<ArrangementCashFlowLine> lines, FinancialArrangementPreview preview)
        => totals == preview.Totals && lines.SequenceEqual(preview.CashFlows);

    private static void RequireNoBlocking(IReadOnlyList<ArrangementDiagnostic> diagnostics, string subject)
    {
        var blocking = diagnostics.FirstOrDefault(d => d.Severity is ArrangementDiagnosticSeverity.Error or ArrangementDiagnosticSeverity.Unsupported);
        Require(blocking is null, $"{subject} cannot be retained: {blocking?.Code}: {blocking?.Message}");
    }

    private static void RequireScenarioShape(int schemaVersion, FinancialArrangementEvidenceScenarios? scenarios)
    {
        if (scenarios is null)
        {
            Require(schemaVersion == SchemaVersion, "Only scenario-bearing packets use the scenario schema version.");
            return;
        }
        Require(schemaVersion == ScenarioSchemaVersion, "Scenario-bearing packets use the scenario schema version.");
        Require((scenarios.CallSelection is null) == (scenarios.Calls is null)
            && (scenarios.PrepaymentSelection is null) == (scenarios.Prepayment is null)
            && (scenarios.Calls is not null || scenarios.Prepayment is not null),
            "Each retained scenario needs both its selection and its result.");
    }

    /// <summary>Recalculates retained scenarios from retained dependencies and compares their complete JSON.</summary>
    private static bool ScenariosReproduce(FinancialArrangementEvidencePacket packet, IBusinessDayCalendarSource calendars,
        IReadOnlyList<CashFlowCurveSnapshot> curves)
    {
        var retained = packet.Scenarios!;
        var replayed = CalculateScenarios(packet.Request, packet.Preview,
            new FinancialArrangementEvidenceScenarioSelection(retained.CallSelection, retained.PrepaymentSelection), calendars, curves);
        return string.Equals(HashScenarios(replayed), HashScenarios(retained), StringComparison.Ordinal);
    }

    private static string HashScenarios(FinancialArrangementEvidenceScenarios scenarios)
        => Integrity.Sha256Digest.Compute(System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(scenarios,
            FinancialArrangementEvidenceJsonContext.Default.FinancialArrangementEvidenceScenarios));
}
