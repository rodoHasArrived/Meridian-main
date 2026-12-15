using System.Text.Json.Serialization;
using Meridian.Contracts.Calendars;
using Meridian.Contracts.SecurityMaster;

namespace Meridian.Contracts.CashFlows.Arrangements;

/// <summary>
/// How a partial prepayment changes the later schedule. The agreement's election is never assumed:
/// a scenario must state one.
/// </summary>
[JsonConverter(typeof(JsonStringEnumConverter<ArrangementPrepaymentApplication>))]
public enum ArrangementPrepaymentApplication
{
    /// <summary>Later scheduled principal (equal principal, level payment or explicit rows) is unchanged and is paid until the balance is exhausted, so the term can shorten. A bullet keeps its maturity and repays the remainder.</summary>
    PreserveInstallments,
    /// <summary>Later installments are recalculated over the remaining scheduled payment dates, so maturity is unchanged. Equal-principal and level-payment repayment only.</summary>
    RecastInstallments
}

/// <summary>A hypothetical voluntary prepayment of <paramref name="Amount"/> principal on a scheduled payment date.</summary>
public sealed record ArrangementPrepaymentElection(DateOnly Date, [property: JsonRequired] decimal Amount);

/// <remarks>
/// <para><c>Application</c>: Required; how later installments respond. Never defaulted.</para>
/// <para><c>AsOfDate</c>: Common as-of date for both projections; defaults to the start date. Effective annual rates need the full life.</para>
/// <para><c>DiscountRate</c>: Optional single annual-compounded analytical discount rate in <paramref name="DiscountRateUnit"/>.</para>
/// </remarks>
public sealed record ArrangementPrepaymentScenarioRequest(
    FinancialArrangementDefinition Definition,
    IReadOnlyList<ArrangementPrepaymentElection>? Prepayments,
    ArrangementPrepaymentApplication? Application,
    DateOnly? AsOfDate = null,
    DateTimeOffset? KnowledgeCutoff = null,
    decimal? DiscountRate = null,
    ArrangementRateUnit? DiscountRateUnit = null,
    StructuredCashFlowScenario RateScenario = StructuredCashFlowScenario.Base,
    IReadOnlyList<CashFlowCurvePin>? CurvePins = null);

/// <summary>One projection: the contractual schedule, or the same arrangement with the selected prepayments.</summary>
/// <remarks>
/// <para><c>EffectiveAnnualRate</c>: Annual-compounded rate (Act/365F) equating start-date net proceeds with later payments; full-life view only.</para>
/// </remarks>
public sealed record ArrangementPrepaymentProjection(
    IReadOnlyList<ArrangementCashFlowLine> CashFlows,
    ArrangementCashFlowTotals Totals,
    decimal? PresentValue,
    decimal? EffectiveAnnualRate,
    string EngineOutputHash);

/// <summary>
/// A prepayment as the engine applied it: after the scheduled principal of that date, so
/// <paramref name="BalanceBefore"/> is the balance available to prepay. Amounts are unsigned.
/// </summary>
public sealed record ArrangementPrepaymentApplied(
    DateOnly Date,
    decimal Amount,
    decimal BalanceBefore,
    decimal BalanceAfter,
    decimal Fee,
    bool RepaysInFull);

/// <summary>
/// The contractual projection beside the same arrangement under stated hypothetical prepayments.
/// Nothing is prepaid, recorded, settled or posted: <see cref="IsConfirmedPrepayment"/> is always false.
/// Totals deltas are prepaid less contractual, in the perspective's payment convention.
/// </summary>
public sealed record FinancialArrangementPrepaymentScenario(
    string DefinitionHash,
    DateOnly AsOfDate,
    ArrangementPrepaymentApplication? Application,
    decimal? DiscountRateFraction,
    string Methodology,
    ArrangementPrepaymentProjection? Contractual,
    ArrangementPrepaymentProjection? Prepaid,
    IReadOnlyList<ArrangementPrepaymentApplied> Applied,
    IReadOnlyList<ArrangementCashDelta> Deltas,
    decimal? InterestDelta,
    decimal? FeesDelta,
    decimal? TotalPaymentsDelta,
    decimal? PresentValueDelta,
    decimal? WeightedAverageLifeDeltaYears,
    DateOnly? ContractualFinalPaymentDate,
    DateOnly? PrepaidFinalPaymentDate,
    IReadOnlyList<ArrangementDiagnostic> Diagnostics)
{
    public bool IsHypothetical => true;
    public bool IsConfirmedPrepayment => false;
    public bool IsFairValue => false;
    public bool IsPostable => false;
    public bool GrantsTransactionAuthority => false;
    public bool IsCalculated => Contractual is not null && Prepaid is not null;
}

/// <summary>
/// Hypothetical voluntary prepayments over builder arrangements. The prepayment is passed to the
/// shared contractual engine as a dated amount assumption with an explicit recast policy, so interest,
/// principal, balances and the early-repayment fee all come from the same walk as the ordinary
/// preview. Pure: no clock, I/O, persistence, ledger, cash or execution effects.
/// </summary>
public static class FinancialArrangementPrepayments
{
    public const int MaxPrepayments = 120;

    public const string Methodology =
        "Base case: the contractual projection with no prepayment. The prepaid case passes each stated amount to the shared engine as a "
        + "voluntary principal prepayment on a scheduled payment date whose accrual period ends that day, so interest for the period "
        + "ending then is unchanged and the next period accrues on the reduced balance. The prepayment follows that date's scheduled "
        + "principal and cannot exceed the remaining balance. Preserve installments keeps later scheduled principal or level payments, "
        + "shortening the term; recast recalculates them over the remaining payment dates. The early-repayment fee is the stated rate on "
        + "the prepaid principal. Annual opening-principal fees follow the reduced contractual balance. Present value discounts at one "
        + "user-supplied annual-compounded rate over Act/365F years. Analytical only: no prepayment behaviour model, refinancing incentive, "
        + "fair value or accounting treatment, and never a confirmed prepayment.";

    /// <summary>
    /// Projects an arrangement with a stated prepayment right to its contractual schedule and under the
    /// selected hypothetical prepayments. Fee kinds whose treatment on early repayment is not stated
    /// (periodic and exit fees) are refused rather than truncated or accelerated.
    /// </summary>
    public static FinancialArrangementPrepaymentScenario Scenario(ArrangementPrepaymentScenarioRequest request,
        IBusinessDayCalendarSource? calendars = null, IReadOnlyList<CashFlowCurveSnapshot>? curves = null)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(request.Definition);
        var d = request.Definition;
        var hash = FinancialArrangementBuilder.Hash(d);
        var asOf = request.AsOfDate ?? d.StartDate;
        var diagnostics = new List<ArrangementDiagnostic>();
        void Issue(string code, ArrangementDiagnosticSeverity severity, string field, string message) => diagnostics.Add(new(code, severity, field, message));
        FinancialArrangementPrepaymentScenario Refused(ArrangementPrepaymentProjection? contractual = null, decimal? discountRate = null)
            => new(hash, asOf, request.Application, discountRate, Methodology, contractual, null, [], [], null, null, null, null, null,
                contractual?.Totals.LastPaymentDate, null, diagnostics);

        if (d.Prepayment is null)
            Issue("PrepaymentRightRequired", ArrangementDiagnosticSeverity.Error, "definition.prepayment",
                "The definition states no voluntary prepayment right; add one (with its early-repayment fee, if any) before projecting a prepayment.");
        if (request.Application is not { } application || !Enum.IsDefined(application))
        {
            Issue("PrepaymentApplicationRequired", ArrangementDiagnosticSeverity.Error, "application",
                "State whether later installments are preserved (shortening the term) or recast over the remaining dates; the agreement's election is never assumed.");
            application = default;
        }
        else if (application == ArrangementPrepaymentApplication.RecastInstallments
            && d.Repayment?.Kind is not (ArrangementRepaymentKind.EqualPrincipal or ArrangementRepaymentKind.LevelPayment))
            Issue("RecastRequiresFormulaRepayment", ArrangementDiagnosticSeverity.Unsupported, "application",
                $"Recasting needs an equal-principal or level-payment formula; {d.Repayment?.Kind} repayment has no formula to recalculate.");

        var elections = request.Prepayments ?? [];
        if (elections.Count == 0)
            Issue("PrepaymentRequired", ArrangementDiagnosticSeverity.Error, "prepayments", "State at least one prepayment date and amount.");
        else if (elections.Count > MaxPrepayments)
            Issue("TooManyRows", ArrangementDiagnosticSeverity.Error, "prepayments", $"At most {MaxPrepayments} prepayments are projected at once.");
        foreach (var election in elections)
        {
            if (election is null)
            { Issue("PrepaymentInvalid", ArrangementDiagnosticSeverity.Error, "prepayments", "A prepayment row is empty."); continue; }
            if (election.Amount <= 0)
                Issue("PrepaymentAmountInvalid", ArrangementDiagnosticSeverity.Error, "prepayments", $"The {election.Date:yyyy-MM-dd} prepayment must be a positive principal amount.");
            else if (decimal.Round(election.Amount, 8) != election.Amount)
                Issue("PrepaymentAmountPrecision", ArrangementDiagnosticSeverity.Error, "prepayments", $"The {election.Date:yyyy-MM-dd} prepayment has more than eight decimal places.");
        }
        if (elections.Where(e => e is not null).Select(e => e.Date).Distinct().Count() != elections.Count(e => e is not null))
            Issue("PrepaymentDuplicate", ArrangementDiagnosticSeverity.Error, "prepayments", "Each prepayment date may appear once; combine amounts on one date.");
        foreach (var fee in d.Fees ?? [])
            if (fee is { Kind: ArrangementFeeKind.PeriodicFixed or ArrangementFeeKind.Exit })
                Issue("PrepaymentFeeTreatmentUndetermined", ArrangementDiagnosticSeverity.Unsupported, "fees",
                    $"The {fee.FeeId} {fee.Kind} fee has no stated treatment when principal is repaid early; it is neither dropped nor accelerated.");
        decimal? discount = null;
        if (request.DiscountRate is not null)
        {
            discount = FinancialArrangementBuilder.ToFraction(request.DiscountRate, request.DiscountRateUnit);
            if (discount is null)
                Issue("RateUnitRequired", ArrangementDiagnosticSeverity.Error, "discountRateUnit", "State the discount rate's unit.");
            else if (discount is < 0m or > 1m)
                Issue("DiscountRateOutOfRange", ArrangementDiagnosticSeverity.Error, "discountRate", "The analytical discount rate must lie between 0% and 100%.");
        }
        if (Blocking(diagnostics))
            return Refused();

        var previewRequest = new FinancialArrangementPreviewRequest(d, asOf, request.KnowledgeCutoff, request.RateScenario, request.CurvePins);
        var basePreview = FinancialArrangementBuilder.CalculatePreview(previewRequest, calendars, curves, exercises: null);
        diagnostics.AddRange(basePreview.Diagnostics);
        if (!basePreview.IsCalculated || basePreview.Totals is null || basePreview.EngineResult is null)
        {
            Issue("BaseCaseNotCalculated", ArrangementDiagnosticSeverity.Error, "definition", "The contractual projection could not be calculated; no prepayment is projected.");
            return Refused();
        }
        var full = asOf == d.StartDate;
        var contractual = Projection(basePreview, discount, full);
        var finalPayment = basePreview.Totals.LastPaymentDate ?? d.MaturityDate;

        // Eligible dates come from the engine's own schedule: a payment date that closes its accrual
        // period, on or after the as-of date and before the final payment.
        var (contract, _) = FinancialArrangementBuilder.BuildEngineContract(d, calendars);
        var periods = ContractualCashFlowEngine.AccrualPeriods(contract!, contract!.Streams[0], calendars);
        foreach (var election in elections)
        {
            var period = periods.FirstOrDefault(p => p.PaymentDate == election.Date);
            if (period is null)
                Issue("PrepaymentDateNotScheduled", ArrangementDiagnosticSeverity.Error, "prepayments",
                    $"{election.Date:yyyy-MM-dd} is not a scheduled payment date; prepayment between payment dates needs an accrued-interest settlement term the definition does not carry.");
            else if (period.AccrualEnd != period.PaymentDate)
                Issue("PrepaymentSplitsAccrual", ArrangementDiagnosticSeverity.Unsupported, "prepayments",
                    $"The {election.Date:yyyy-MM-dd} payment date differs from its accrual end ({period.AccrualEnd:yyyy-MM-dd}); a prepayment there would split an accrual period.");
            else if (election.Date < asOf)
                Issue("PrepaymentBeforeAsOf", ArrangementDiagnosticSeverity.Error, "prepayments",
                    $"{election.Date:yyyy-MM-dd} is before the as-of date; a hypothetical prepayment cannot be placed in the past.");
            else if (election.Date >= finalPayment)
                Issue("PrepaymentOnFinalPayment", ArrangementDiagnosticSeverity.Error, "prepayments",
                    $"{election.Date:yyyy-MM-dd} is on or after the final payment date; the remaining principal is already due then.");
        }
        if (Blocking(diagnostics))
            return Refused(contractual, discount);

        var policy = application == ArrangementPrepaymentApplication.RecastInstallments ? CashFlowRecastPolicy.Recast : CashFlowRecastPolicy.PreservePayments;
        var assumptions = elections.OrderBy(e => e.Date)
            .Select(e => new CashFlowPrepaymentAssumption(FinancialArrangementBuilder.StreamId, e.Date, e.Date.AddDays(1),
                CashFlowPrepaymentMethod.Amount, e.Amount, Policy: policy))
            .ToArray();
        var prepaidPreview = FinancialArrangementBuilder.CalculatePreview(previewRequest, calendars, curves, exercises: null, assumptions);
        if (!prepaidPreview.IsCalculated || prepaidPreview.Totals is null || prepaidPreview.EngineResult is null)
        {
            foreach (var issue in prepaidPreview.Diagnostics.Where(x => x.Severity is ArrangementDiagnosticSeverity.Error or ArrangementDiagnosticSeverity.Unsupported))
                Issue("PrepaymentNotCalculated", ArrangementDiagnosticSeverity.Error, "prepayments", issue.Message);
            if (!Blocking(diagnostics))
                Issue("PrepaymentNotCalculated", ArrangementDiagnosticSeverity.Error, "prepayments", "The prepaid projection could not be calculated.");
            return Refused(contractual, discount);
        }

        // The engine clips an amount to the remaining balance; a clipped prepayment is a refusal here,
        // never a silently smaller prepayment.
        var applied = new List<ArrangementPrepaymentApplied>();
        var events = prepaidPreview.EngineResult.Events;
        foreach (var assumption in assumptions)
        {
            var e = events.FirstOrDefault(x => x.Date == assumption.StartDate);
            var available = e is null ? 0m : e.OpeningBalance - e.ScheduledPrincipal;
            if (e is null || e.ForecastPrepayment != assumption.Value)
            {
                Issue("PrepaymentExceedsBalance", ArrangementDiagnosticSeverity.Error, "prepayments",
                    $"On {assumption.StartDate:yyyy-MM-dd} the balance after scheduled principal is {available:0.########}; a prepayment of {assumption.Value:0.########} exceeds it.");
                continue;
            }
            applied.Add(new(e.Date, e.ForecastPrepayment, available, e.ClosingBalance, e.PrepaymentPenalty, e.ClosingBalance == 0));
        }
        if (Blocking(diagnostics))
            return Refused(contractual, discount);

        var prepaid = Projection(prepaidPreview, discount, full);
        static Dictionary<(DateOnly Date, ArrangementCashFlowComponent Component), decimal> ByKey(IEnumerable<ArrangementCashFlowLine> lines)
            => lines.GroupBy(l => (l.Date, l.Component)).ToDictionary(g => g.Key, g => g.Sum(l => l.Amount));
        var before = ByKey(basePreview.CashFlows);
        var after = ByKey(prepaidPreview.CashFlows);
        var deltas = before.Keys.Union(after.Keys)
            .OrderBy(k => k.Date).ThenBy(k => k.Component)
            .Select(k => new ArrangementCashDelta(k.Date, k.Component, before.GetValueOrDefault(k), after.GetValueOrDefault(k)))
            .Where(x => x.Delta != 0)
            .ToArray();
        var b = contractual.Totals;
        var a = prepaid.Totals;
        return new(hash, asOf, application, discount, Methodology, contractual, prepaid, applied, deltas,
            a.Interest - b.Interest, a.Fees - b.Fees, a.TotalPayments - b.TotalPayments,
            prepaid.PresentValue - contractual.PresentValue,
            a.WeightedAverageLifeYears - b.WeightedAverageLifeYears,
            b.LastPaymentDate, a.LastPaymentDate, diagnostics);
    }

    private static ArrangementPrepaymentProjection Projection(FinancialArrangementPreview preview, decimal? discount, bool full)
        => new(preview.CashFlows, preview.Totals!,
            discount is { } rate ? FinancialArrangementAnalysis.PresentValue(preview.CashFlows, preview.AsOfDate, rate, preview.Definition.Perspective) : null,
            full ? FinancialArrangementAnalysis.EffectiveAnnualCost(preview) : null,
            preview.EngineResult!.Evidence.OutputHash);

    private static bool Blocking(IEnumerable<ArrangementDiagnostic> diagnostics)
        => diagnostics.Any(x => x.Severity is ArrangementDiagnosticSeverity.Error or ArrangementDiagnosticSeverity.Unsupported);
}
