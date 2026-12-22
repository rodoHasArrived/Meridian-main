using Meridian.Contracts.Calendars;

namespace Meridian.Contracts.CashFlows.Arrangements;

/// <summary>
/// The delayed-draw component: planned advances after the start date under a non-revolving commitment,
/// and the commitment fee on what is still undrawn. The shared engine owns the balance, interest and
/// repayment that follow each draw (<see cref="ContractualCashFlowStream.Draws"/>) and the day-count
/// fraction of each fee segment; this component owns the commitment, the supported combinations and
/// the fee on it.
/// </summary>
/// <remarks>
/// Refused rather than approximated: equal-principal and level-payment repayment (how a later draw
/// changes installments is a separate term), calls, puts and prepayment (their effect on undrawn
/// commitment is unstated), payment-in-kind interest, opening-balance fees, and any draw after the
/// loan is fully repaid or amortization has begun. Revolving commitments are not represented.
/// </remarks>
public static class FinancialArrangementDrawdowns
{
    public const string CapabilityName = "DelayedDraws";

    /// <summary>Rate basis of every planned draw line.</summary>
    public const string PlannedDrawBasis = "PlannedDraw";

    /// <summary>Rate basis of every commitment fee line.</summary>
    public const string CommitmentFeeBasis = "Commitment:AnnualRateOnUndrawnCommitment";

    private const int MaxDraws = 1200;

    /// <summary>Undrawn commitment over one accrual segment, in which it does not change.</summary>
    internal sealed record UndrawnSegment(
        string PeriodId, DateOnly Start, DateOnly End, DateOnly PaymentDate, decimal YearFraction, decimal Undrawn);

    /// <summary>Principal advanced on the start date plus every planned draw.</summary>
    internal static decimal FundedPrincipal(FinancialArrangementDefinition d) => FundedThrough(d, DateOnly.MaxValue);

    internal static bool HasPlannedDraws(FinancialArrangementDefinition d) => d.Drawdowns?.Draws is { Count: > 0 };

    /// <summary>The first planned draw on or after the as-of date; earlier draws are assumed funded as stated.</summary>
    internal static DateOnly? FirstPendingDraw(FinancialArrangementDefinition d, DateOnly asOf)
        => (d.Drawdowns?.Draws ?? []).Where(x => x is not null && x.Date >= asOf).Select(x => (DateOnly?)x.Date).Min();

    internal static IReadOnlyList<ContractualPrincipalDraw>? EngineDraws(FinancialArrangementDefinition d)
        => HasPlannedDraws(d) ? d.Drawdowns!.Draws!.OrderBy(x => x.Date).Select(x => new ContractualPrincipalDraw(x.Date, x.Amount)).ToArray() : null;

    internal static void Validate(FinancialArrangementDefinition d, FinancialArrangementTemplateDescriptor template, List<ArrangementDiagnostic> issues)
    {
        if (d.Drawdowns is not { } terms)
            return;
        const string Field = "drawdowns";
        void Error(string code, string field, string message) => issues.Add(new(code, ArrangementDiagnosticSeverity.Error, field, message));
        void Unsupported(string code, string message) => issues.Add(new(code, ArrangementDiagnosticSeverity.Unsupported, Field, message));

        if (!template.AllowsDrawdowns)
            Unsupported("DrawdownsNotSupportedByTemplate", $"Delayed draws are not part of the {template.Title} template.");
        if (d.Repayment.Kind is ArrangementRepaymentKind.EqualPrincipal or ArrangementRepaymentKind.LevelPayment)
            Unsupported("DrawdownsRepaymentUnsupported",
                "How a later draw changes equal-principal or level-payment installments is not stated; use bullet, explicit or interest-only-then-amortizing repayment.");
        if (d.Calls is { Count: > 0 } || d.Puts is { Count: > 0 })
            Unsupported("DrawdownsWithExerciseRightsUnsupported", "The effect of a call or put on undrawn commitment is not stated, so they are not combined with delayed draws.");
        if (d.Prepayment is not null)
            Unsupported("DrawdownsWithPrepaymentUnsupported", "The effect of a voluntary prepayment on undrawn commitment is not stated, so it is not combined with delayed draws.");
        if (d.CapitalizedInterest is not null)
            Unsupported("DrawdownsWithCapitalizedInterestUnsupported", "Whether capitalized interest uses commitment is not stated, so payment-in-kind interest is not combined with delayed draws.");
        if (FinancialArrangementBuilder.HasOpeningBalanceFee(d))
            Unsupported("DrawdownsWithOpeningBalanceFeeUnsupported", "An opening-balance fee does not state how principal drawn inside a period is charged; it is not combined with delayed draws.");

        if (terms.CommitmentAmount <= 0 || terms.CommitmentAmount < d.Principal)
            Error("CommitmentInvalid", $"{Field}.commitmentAmount", "The commitment must be positive and cover the principal advanced on the start date.");
        if (terms.AvailabilityEndDate <= d.StartDate || terms.AvailabilityEndDate > d.MaturityDate)
            Error("AvailabilityOutsideTerm", $"{Field}.availabilityEndDate", "The availability end date must fall after the start date and on or before maturity.");

        var draws = terms.Draws ?? [];
        if (draws.Count > MaxDraws)
        {
            Error("TooManyRows", $"{Field}.draws", $"At most {MaxDraws} draws are supported.");
            return;
        }
        if (draws.Any(x => x is null || x.Amount <= 0))
        {
            Error("DrawInvalid", $"{Field}.draws", "Each draw needs a date and a positive amount.");
            return;
        }
        if (draws.Any(x => x.Date <= d.StartDate || x.Date > terms.AvailabilityEndDate || x.Date >= d.MaturityDate))
            Error("DrawOutsideAvailability", $"{Field}.draws", "Each draw must fall after the start date, on or before the availability end date and before maturity; the start-date advance is the principal.");
        if (draws.Select(x => x.Date).Distinct().Count() != draws.Count)
            Error("DrawDuplicate", $"{Field}.draws", "Each draw date may appear once; add same-day draws together.");
        var remaining = terms.CommitmentAmount - d.Principal;
        foreach (var draw in draws)
        {
            if (draw.Amount > remaining)
            {
                Error("DrawsExceedCommitment", $"{Field}.draws",
                    $"The start-date principal and planned draws exceed the {terms.CommitmentAmount:N2} commitment; repayment does not restore it.");
                return;
            }
            remaining -= draw.Amount;
        }
        ValidateExplicitRepayments(d, draws, issues);
    }

    /// <summary>
    /// Total repayments can match total funding and still repay principal before it is drawn, so the
    /// balance is walked in date order with the engine's own rule: a draw precedes that date's repayment.
    /// </summary>
    private static void ValidateExplicitRepayments(FinancialArrangementDefinition d, IReadOnlyList<ArrangementPlannedDraw> draws, List<ArrangementDiagnostic> issues)
    {
        if (draws.Count == 0 || d.Repayment.Kind != ArrangementRepaymentKind.ExplicitSchedule
            || d.Repayment.Schedule is not { Count: > 0 } rows || issues.Any(x => x.Severity == ArrangementDiagnosticSeverity.Error))
            return;
        var balance = d.Principal;
        foreach (var (date, isRepayment, amount) in draws.Select(x => (x.Date, false, x.Amount))
                     .Concat(rows.Select(x => (x.PaymentDate, true, x.Amount))).OrderBy(x => x.Item1).ThenBy(x => x.Item2))
        {
            if (!isRepayment && balance == 0)
            {
                issues.Add(new("DrawAfterFullRepayment", ArrangementDiagnosticSeverity.Unsupported, "drawdowns.draws",
                    FormattableString.Invariant($"The {date:yyyy-MM-dd} draw follows full repayment; a loan that is repaid and redrawn is not modeled.")));
                return;
            }
            balance += isRepayment ? -amount : amount;
            if (balance < 0)
            {
                issues.Add(new("RepaymentExceedsDrawnBalance", ArrangementDiagnosticSeverity.Error, "repayment.schedule",
                    FormattableString.Invariant($"The {date:yyyy-MM-dd} repayment exceeds the principal drawn by then.")));
                return;
            }
        }
    }

    /// <summary>Undrawn commitment by accrual segment until it lapses; empty unless a commitment fee needs it.</summary>
    internal static IReadOnlyList<UndrawnSegment> UndrawnSegments(FinancialArrangementDefinition d,
        ContractualCashFlowContract contract, IBusinessDayCalendarSource? calendars)
    {
        if (d.Drawdowns is not { } terms || d.Fees?.Any(f => f.Kind == ArrangementFeeKind.Commitment) != true)
            return [];
        DateOnly[] cuts = [.. (terms.Draws ?? []).Select(x => x.Date), terms.AvailabilityEndDate];
        return ContractualCashFlowEngine.AccrualSegments(contract, contract.Streams[0], cuts, calendars)
            .Where(s => s.Start < terms.AvailabilityEndDate)
            .Select(s => new UndrawnSegment(s.PeriodId, s.Start, s.End, s.PaymentDate, s.YearFraction, terms.CommitmentAmount - FundedThrough(d, s.Start)))
            .Where(s => s.Undrawn > 0)
            .ToArray();
    }

    internal static void ValidateResolved(FinancialArrangementDefinition d, DateOnly asOf, IReadOnlyList<UndrawnSegment> undrawn,
        ContractualCashFlowResult result, List<ArrangementDiagnostic> diagnostics)
    {
        if (d.Drawdowns is not { } terms)
            return;
        if (undrawn.Any(s => s.PaymentDate < s.End))
            diagnostics.Add(new("FeePaidBeforeAccrualEnd", ArrangementDiagnosticSeverity.Unsupported, "fees", "Commitment fees require payment on or after the accrual end."));
        if (undrawn.Count > 0 && result.Evidence.Warnings.Any(w => w.StartsWith("CalendarCoverageExceeded:", StringComparison.Ordinal)))
            diagnostics.Add(new("FeeCalendarCoverageMissing", ArrangementDiagnosticSeverity.Error, "fees", "The declared calendar does not cover the contractual fee schedule."));
        if ((terms.Draws ?? []).Any(x => x.Date < asOf))
            diagnostics.Add(new("PastDrawsAssumedFunded", ArrangementDiagnosticSeverity.Info, "drawdowns.draws",
                "Draws dated before the as-of date are assumed funded as stated; nothing here confirms them."));
    }

    /// <summary>One line per segment, so each charge can be reproduced from its undrawn amount, rate and fraction.</summary>
    internal static IEnumerable<ArrangementCashFlowLine> CommitmentFeeLines(FinancialArrangementDefinition d, ArrangementFee fee,
        IReadOnlyList<UndrawnSegment> undrawn, DateOnly asOf, decimal sign)
    {
        var annualRate = FinancialArrangementBuilder.ToFraction(fee.Amount, d.RateUnit)!.Value;
        foreach (var s in undrawn.Where(s => s.PaymentDate >= asOf))
        {
            var accrued = decimal.Round(s.Undrawn * annualRate * s.YearFraction, 8, MidpointRounding.AwayFromZero);
            if (accrued != 0)
                yield return new(s.PaymentDate, ArrangementCashFlowComponent.Fee, fee.FeeId, sign * accrued, s.Start, s.End, null, null, CommitmentFeeBasis)
                {
                    FeeAccrual = new(s.PeriodId, fee.Amount, d.RateUnit!.Value, d.DayCount, s.YearFraction) { UndrawnCommitment = s.Undrawn }
                };
        }
    }

    internal static string Assumption(FinancialArrangementDefinition d, ArrangementDrawdownTerms terms)
    {
        var draws = (terms.Draws ?? []).Where(x => x is not null).OrderBy(x => x.Date)
            .Select(x => FormattableString.Invariant($"{x.Amount} on {x.Date:yyyy-MM-dd}")).ToArray();
        return FormattableString.Invariant($"Commitment {terms.CommitmentAmount} including {d.Principal} advanced on the start date; planned draws: {(draws.Length == 0 ? "none" : string.Join("; ", draws))}. ")
            + FormattableString.Invariant($"Undrawn commitment lapses on {terms.AvailabilityEndDate:yyyy-MM-dd}. The borrower elects each draw, so planned draws are assumptions, not confirmed funding. ")
            + "A draw accrues interest from its date at the rate in force for the current accrual period. "
            + "Fees stated as a percent of original principal use the start-date advance, not the commitment.";
    }

    internal static ArrangementCapability Capability(bool calculated)
        => new(CapabilityName, calculated ? ArrangementSupportLevel.Partial : ArrangementSupportLevel.Unsupported,
            "Planned draws change the balance, interest and repayment, and a commitment fee accrues daily on what is undrawn. "
            + "Whether and when the borrower draws is an assumption; borrowing conditions, revolving availability and drawn-amount forecasts are not modeled.");

    private static decimal FundedThrough(FinancialArrangementDefinition d, DateOnly date)
    {
        var funded = d.Principal;
        // Validation refuses draws above the commitment; this only keeps an invalid definition from overflowing first.
        foreach (var draw in (d.Drawdowns?.Draws ?? []).Where(x => x is not null && x.Amount > 0 && x.Date <= date))
            funded = draw.Amount > decimal.MaxValue - funded ? decimal.MaxValue : funded + draw.Amount;
        return funded;
    }
}
