using Meridian.Contracts.Calendars;

namespace Meridian.Contracts.CashFlows.Arrangements;

/// <remarks>
/// <para><c>AsOfDate</c>: Common as-of date for every scenario; defaults to the start date. Effective annual rates need the full life.</para>
/// <para><c>ExerciseDates</c>: Optional subset of eligible put dates; omitted means every eligible date on or after the as-of date.</para>
/// <para><c>DiscountRate</c>: Optional single annual-compounded analytical discount rate in <paramref name="DiscountRateUnit"/>.</para>
/// </remarks>
public sealed record ArrangementPutScenarioRequest(
    FinancialArrangementDefinition Definition,
    DateOnly? AsOfDate = null,
    DateTimeOffset? KnowledgeCutoff = null,
    IReadOnlyList<DateOnly>? ExerciseDates = null,
    decimal? DiscountRate = null,
    ArrangementRateUnit? DiscountRateUnit = null);

/// <summary>
/// One hypothetical holder put: whole redemption on one eligible put date at the put price. It is
/// never a confirmed redemption and says nothing about whether a holder would exercise.
/// </summary>
/// <remarks>
/// <para><c>EffectiveAnnualRate</c>: Annual-compounded rate (Act/365F) equating start-date net proceeds with the scenario's later payments; the holder's return for a lender, the cost for a borrower. Full-life view only.</para>
/// </remarks>
public sealed record ArrangementPutScenario(
    string ScenarioId,
    DateOnly ExerciseDate,
    DateOnly PutEntryStartDate,
    decimal PutPricePercentOfPar,
    IReadOnlyList<ArrangementCashFlowLine> CashFlows,
    ArrangementCashFlowTotals Totals,
    decimal? PresentValue,
    decimal? EffectiveAnnualRate,
    decimal? InterestDeltaVsMaturity,
    decimal? TotalPaymentsDeltaVsMaturity,
    string EngineOutputHash)
{
    public bool IsHypothetical => true;
    public bool IsConfirmedRedemption => false;
}

/// <summary>
/// The to-maturity base case beside each hypothetical holder put. Nothing is exercised, recorded or
/// valued: the scenarios are contractual cash under a stated selection, not option value or fair value.
/// </summary>
public sealed record FinancialArrangementPutScenarios(
    string DefinitionHash,
    DateOnly AsOfDate,
    decimal? DiscountRateFraction,
    string Methodology,
    ArrangementCallScenario? ToMaturity,
    IReadOnlyList<ArrangementPutScenario> Puts,
    IReadOnlyList<ArrangementDiagnostic> Diagnostics)
{
    public bool IsHypothetical => true;
    public bool IsOptionValue => false;
    public bool IsFairValue => false;
    public bool GrantsTransactionAuthority => false;
}

public static partial class FinancialArrangementScenarios
{
    public const string PutScenarioMethodology =
        "Base case: the contractual projection to maturity; the put is not assumed. Each put scenario passes one hypothetical, "
        + "whole-balance holder put to the shared engine on an eligible Bermudan coupon date, with the election treated as given on the "
        + "exercise date. The engine pays the coupon due that date, redeems the outstanding principal at the put price and reports the "
        + "price difference from par as a separate redemption premium line (negative below par); no later cash follows. Present value and "
        + "effective annual rate use the same single analytical rate and Act/365F convention as call scenarios. Analytical only: no option "
        + "value, exercise probability or optimal-exercise rule, and never a confirmed redemption.";

    /// <summary>
    /// Projects a puttable fixed-rate bullet to maturity and under each selected hypothetical holder put,
    /// through the same engine exercise path as calls. Periodic and exit fees are refused, as for calls.
    /// </summary>
    public static FinancialArrangementPutScenarios PutScenarios(ArrangementPutScenarioRequest request,
        IBusinessDayCalendarSource? calendars = null)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(request.Definition);
        var run = RunExerciseScenarios(CashFlowExerciseSide.Put, request.Definition, request.AsOfDate, request.KnowledgeCutoff,
            request.ExerciseDates, request.DiscountRate, request.DiscountRateUnit, calendars);
        var puts = run.Exercises.Select(x =>
        {
            var s = Scenario($"put:{x.Date:yyyy-MM-dd}", x.Date, x.EntryStart, x.Price, x.Preview, run.ToMaturity, run.Discount, run.Full);
            return new ArrangementPutScenario(s.ScenarioId, x.Date, x.EntryStart, x.Price, s.CashFlows, s.Totals, s.PresentValue,
                s.EffectiveAnnualRate, s.InterestDeltaVsMaturity, s.TotalPaymentsDeltaVsMaturity, s.EngineOutputHash);
        }).ToArray();
        return new(run.Hash, run.AsOf, run.Discount, PutScenarioMethodology, run.ToMaturity, puts, run.Diagnostics);
    }
}
