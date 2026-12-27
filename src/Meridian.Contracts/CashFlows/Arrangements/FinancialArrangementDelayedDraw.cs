using System.Globalization;
using System.Text.Json.Serialization;
using Meridian.Contracts.Calendars;

namespace Meridian.Contracts.CashFlows.Arrangements;

/// <summary>A slice of an accrual period over which the undrawn commitment is constant.</summary>
public sealed record ArrangementUndrawnSegment(DateOnly Start, DateOnly End, decimal Undrawn, decimal YearFraction);

/// <summary>
/// The commitment over one accrual period. <c>OpeningUndrawn</c> is before any movement on the first
/// day, so <c>OpeningUndrawn - Drawn - Cancelled - Expired = ClosingUndrawn</c> and each closing amount is the next
/// opening amount.
/// </summary>
public sealed record ArrangementCommitmentPeriod(
    string PeriodId, DateOnly AccrualStart, DateOnly AccrualEnd, DateOnly PaymentDate,
    decimal OpeningUndrawn, decimal Drawn, decimal Expired, decimal ClosingUndrawn,
    IReadOnlyList<ArrangementUndrawnSegment> Segments)
{
    /// <summary>Undrawn commitment permanently cancelled in the period. Zero, and omitted from JSON, without a stated reduction.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public decimal Cancelled { get; init; }

    public bool Reconciles => OpeningUndrawn - Drawn - Cancelled - Expired == ClosingUndrawn;
}

/// <summary>The whole commitment: every unit is drawn on a stated date, cancelled by a stated reduction or expires undrawn.</summary>
public sealed record ArrangementCommitmentUtilization(
    decimal Commitment, decimal TotalDrawn, decimal ExpiredUndrawn, DateOnly CommitmentTerminationDate,
    IReadOnlyList<ArrangementCommitmentPeriod> Periods)
{
    /// <summary>Total of the stated reductions. Zero, and omitted from JSON, without one.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public decimal TotalCancelled { get; init; }

    public bool Reconciles => Commitment == TotalDrawn + TotalCancelled + ExpiredUndrawn && Periods.Count > 0
        && Periods.All(p => p.Reconciles) && Periods[0].OpeningUndrawn == Commitment && Periods[^1].ClosingUndrawn == 0m
        && Periods.Zip(Periods.Skip(1)).All(p => p.First.ClosingUndrawn == p.Second.OpeningUndrawn);
}

/// <summary>
/// The delayed-draw component: a non-revolving commitment advanced on stated dates, with an optional
/// fee on what remains undrawn. It is independent of how interest is set, so the fixed and floating
/// templates share it. The shared engine owns balances and interest on each advance; this component
/// owns the commitment, the undrawn base and the supported combinations. Pure: no clock, I/O,
/// persistence, ledger or execution effects, and no connection to a serviced loan's actual draws.
/// </summary>
public static class FinancialArrangementDelayedDraw
{
    public const string CapabilityName = "DelayedDraw";
    private const string Field = "delayedDraw";
    private const int MaxDraws = 1200;

    /// <summary>
    /// Every principal advance of a definition in date order: the stated draws, or the whole principal on
    /// the start date. Consumers that need proceeds read this rather than assuming one initial advance.
    /// </summary>
    public static IReadOnlyList<ArrangementDraw> Advances(FinancialArrangementDefinition definition)
    {
        ArgumentNullException.ThrowIfNull(definition);
        return definition.DelayedDraw is { } terms
            ? (terms.Draws ?? []).Where(d => d is not null).OrderBy(d => d.Date).ToArray()
            : [new(definition.StartDate, definition.Principal)];
    }

    internal static string SourceVersion(FinancialArrangementDefinition d)
        => d.DelayedDraw is null ? FinancialArrangementVersions.Builder : FinancialArrangementVersions.DelayedDraw;

    /// <summary>The balance outstanding from the start date: the start-date draw, if any.</summary>
    internal static decimal InitialPrincipal(FinancialArrangementDefinition d)
        => d.DelayedDraw is null ? d.Principal : Advances(d).Where(x => x.Date == d.StartDate).Sum(x => x.Amount);

    /// <summary>Everything advanced over the term: the whole principal, or the total of the stated draws.</summary>
    internal static decimal TotalAdvanced(FinancialArrangementDefinition d)
        => d.DelayedDraw is null ? d.Principal : Advances(d).Sum(x => x.Amount);

    internal static ArrangementCommitmentReduction[] Reductions(FinancialArrangementDefinition d)
        => (d.DelayedDraw?.Reductions ?? []).Where(x => x is not null).OrderBy(x => x.Date).ToArray();

    /// <summary>
    /// Equal installments divide the total drawn, which is settled only once the commitment terminates.
    /// An earlier or same-day first installment is refused with the smallest interest-only count that works.
    /// </summary>
    internal static ArrangementDiagnostic? RepaymentStartIssue(FinancialArrangementDefinition d, IReadOnlyList<DateOnly> paymentDates, int interestOnlyPeriods)
    {
        if (d.DelayedDraw is not { } terms || paymentDates[interestOnlyPeriods] > terms.CommitmentTerminationDate)
            return null;
        var needed = paymentDates.Count(date => date <= terms.CommitmentTerminationDate);
        return new("AmortizationStartsBeforeCommitmentEnds", ArrangementDiagnosticSeverity.Error, "repayment.interestOnlyPeriods",
            string.Create(CultureInfo.InvariantCulture, $"The first equal repayment would fall on {paymentDates[interestOnlyPeriods]:yyyy-MM-dd}, but the amount drawn is not settled until the commitment terminates on {terms.CommitmentTerminationDate:yyyy-MM-dd}. ")
            + (needed < paymentDates.Count
                ? string.Create(CultureInfo.InvariantCulture, $"State at least {needed} interest-only periods, or list explicit repayments.")
                : "No payment date remains after it; use bullet or explicit repayment."));
    }

    internal static IReadOnlyList<ContractualPrincipalAdvance>? LaterAdvances(FinancialArrangementDefinition d)
    {
        if (d.DelayedDraw is null)
            return null;
        var later = Advances(d).Where(x => x.Date > d.StartDate).Select(x => new ContractualPrincipalAdvance(x.Date, x.Amount)).ToArray();
        return later.Length > 0 ? later : null;
    }

    internal static void ValidateFeeBasis(FinancialArrangementDefinition d, ArrangementFee fee, List<ArrangementDiagnostic> issues)
    {
        void Add(string code, ArrangementDiagnosticSeverity severity, string message) => issues.Add(new(code, severity, "fees", message));
        if (d.DelayedDraw is null)
        {
            if (fee.Basis is ArrangementFeeBasis.AnnualRateOnUndrawnCommitment or ArrangementFeeBasis.PercentOfCommitment or ArrangementFeeBasis.PercentOfEventAmount)
                Add("CommitmentBasisNotApplicable", ArrangementDiagnosticSeverity.Unsupported,
                    "A commitment-based fee needs delayed-draw terms; without them there is no commitment separate from the principal.");
            return;
        }
        if (FinancialArrangementEventFees.ValidateBasis(d, fee, issues))
            return;
        if ((fee.Kind == ArrangementFeeKind.Commitment) != (fee.Basis == ArrangementFeeBasis.AnnualRateOnUndrawnCommitment))
            Add("CommitmentFeeBasisInvalid", ArrangementDiagnosticSeverity.Error,
                "A commitment fee is stated as an annual rate on the undrawn commitment, and only a commitment fee uses that basis.");
        else if (fee.Basis == ArrangementFeeBasis.PercentOfOriginalPrincipal)
            Add("FeeBasisAmbiguousForDelayedDraw", ArrangementDiagnosticSeverity.Error,
                "Percent of original principal does not say whether undrawn amounts count. State PercentOfCommitment or a fixed amount.");
    }

    internal static void Validate(FinancialArrangementDefinition d, FinancialArrangementTemplateDescriptor template, List<ArrangementDiagnostic> issues)
    {
        void Add(string code, ArrangementDiagnosticSeverity severity, string field, string message) => issues.Add(new(code, severity, field, message));
        void Error(string code, string field, string message) => Add(code, ArrangementDiagnosticSeverity.Error, field, message);
        if (d.DelayedDraw is not { } terms)
        {
            if (template.UsesDelayedDraw)
                Error("DelayedDrawTermsRequired", Field, "State the commitment termination date and at least one dated draw; a draw schedule is never assumed.");
            return;
        }
        if (!template.UsesDelayedDraw)
        {
            Add("DelayedDrawNotSupportedByTemplate", ArrangementDiagnosticSeverity.Unsupported, Field, $"Delayed draws are not part of the {template.Title} template.");
            return;
        }
        var end = terms.CommitmentTerminationDate;
        if (end <= d.StartDate || end > d.MaturityDate)
            Error("CommitmentTerminationOutsideTerm", $"{Field}.commitmentTerminationDate", "The commitment must terminate after the start date and on or before maturity.");
        const string DrawsField = $"{Field}.draws";
        var draws = terms.Draws ?? [];
        if (draws.Count == 0)
        {
            Error("DrawsRequired", DrawsField, "List at least one dated draw; a draw schedule is never assumed.");
            return;
        }
        if (draws.Count > MaxDraws)
        {
            Error("TooManyRows", DrawsField, $"At most {MaxDraws} draws are supported.");
            return;
        }
        if (draws.Any(x => x is null || x.Amount <= 0))
        {
            Error("DrawInvalid", DrawsField, "Each draw must have a date and a positive amount.");
            return;
        }
        if (draws.Any(x => x.Date < d.StartDate || x.Date > end || x.Date >= d.MaturityDate))
            Error("DrawOutsideCommitmentPeriod", DrawsField, "Each draw must fall from the start date through the commitment termination date, and before maturity.");
        if (draws.Select(x => x.Date).Distinct().Count() != draws.Count)
            Error("DrawDuplicate", DrawsField, "Each draw date may appear once.");
        // Compared by running subtraction so extreme inputs cannot overflow the sum.
        var undrawn = d.Principal;
        foreach (var draw in draws)
        {
            if (draw.Amount > undrawn)
            {
                Error("DrawsExceedCommitment", DrawsField,
                    string.Create(CultureInfo.InvariantCulture, $"The draws exceed the {d.Principal} commitment; a delayed-draw loan cannot advance more than was committed."));
                return;
            }
            undrawn -= draw.Amount;
        }
        if (!ValidateReductions(d, terms, ref undrawn, issues))
            return;
        if (undrawn > 0)
            Add("UndrawnCommitmentExpires", ArrangementDiagnosticSeverity.Info, DrawsField,
                string.Create(CultureInfo.InvariantCulture, $"{undrawn} of the commitment is not drawn in this schedule and expires on {end:yyyy-MM-dd}."));
        if (d.Repayment is { Kind: ArrangementRepaymentKind.ExplicitSchedule, Schedule: { Count: > 0 } rows } && rows.All(r => r is { Amount: > 0 }))
            ValidateRepayments(draws, rows, issues);
    }

    /// <summary>
    /// Each reduction cancels commitment that no stated draw uses. Draws and reductions only ever lower the
    /// undrawn amount, so checking their total against the commitment also covers every date in between.
    /// </summary>
    private static bool ValidateReductions(FinancialArrangementDefinition d, ArrangementDelayedDrawTerms terms, ref decimal undrawn,
        List<ArrangementDiagnostic> issues)
    {
        const string ReductionsField = $"{Field}.reductions";
        bool Refuse(string code, string message)
        {
            issues.Add(new(code, ArrangementDiagnosticSeverity.Error, ReductionsField, message));
            return false;
        }
        if (terms.Reductions is not { } reductions)
            return true;
        if (reductions.Count == 0)
            return Refuse("CommitmentReductionsEmpty", "Omit reductions rather than sending an empty list.");
        if (reductions.Count > MaxDraws)
            return Refuse("TooManyRows", $"At most {MaxDraws} commitment reductions are supported.");
        if (reductions.Any(x => x is null || x.Amount <= 0))
            return Refuse("CommitmentReductionInvalid", "Each commitment reduction must have a date and a positive amount.");
        if (reductions.Any(x => string.IsNullOrWhiteSpace(x.Reason)))
            return Refuse("CommitmentReductionReasonRequired", "Each commitment reduction records the clause or election it comes from.");
        if (reductions.Any(x => x.Date <= d.StartDate || x.Date >= terms.CommitmentTerminationDate))
            return Refuse("CommitmentReductionOutsideCommitmentPeriod", "Each reduction must fall after the start date and before the commitment termination date, when any remaining undrawn amount expires anyway.");
        if (reductions.Select(x => x.Date).Distinct().Count() != reductions.Count)
            return Refuse("CommitmentReductionDuplicate", "Each reduction date may appear once.");
        foreach (var reduction in reductions)
        {
            if (reduction.Amount > undrawn)
                return Refuse("CommitmentReductionsExceedUndrawn",
                    string.Create(CultureInfo.InvariantCulture, $"The stated draws and reductions together exceed the {d.Principal} commitment; a reduction can only cancel commitment that no draw uses."));
            undrawn -= reduction.Amount;
        }
        return true;
    }

    /// <summary>Repayments may start while draws continue, but can never exceed what has been drawn so far.</summary>
    private static void ValidateRepayments(IReadOnlyList<ArrangementDraw> draws, IReadOnlyList<SecurityMaster.StructuredPrincipalScheduleEntry> rows,
        List<ArrangementDiagnostic> issues)
    {
        const string RepaymentField = "repayment.schedule";
        var drawDates = draws.Select(x => x.Date).ToHashSet();
        if (rows.Any(r => drawDates.Contains(r.PaymentDate)))
        {
            issues.Add(new("DrawAndRepaymentSameDate", ArrangementDiagnosticSeverity.Unsupported, RepaymentField,
                "A draw and a scheduled repayment on one date have no stated order; date one of them differently or state the net amount."));
            return;
        }
        var balance = 0m;
        foreach (var (date, change) in draws.Select(x => (x.Date, x.Amount)).Concat(rows.Select(r => (r.PaymentDate, -r.Amount))).OrderBy(x => x.Item1))
        {
            if (change < 0 && -change > balance)
            {
                issues.Add(new("PrincipalScheduleExceedsDrawn", ArrangementDiagnosticSeverity.Error, RepaymentField,
                    string.Create(CultureInfo.InvariantCulture, $"The {date:yyyy-MM-dd} repayment of {-change} exceeds the {balance} drawn and outstanding on that date.")));
                return;
            }
            balance += change;
        }
        if (balance > 0)
            issues.Add(new("BalloonAtMaturity", ArrangementDiagnosticSeverity.Info, RepaymentField,
                string.Create(CultureInfo.InvariantCulture, $"The unscheduled {balance} of drawn principal is repaid as a balloon at maturity.")));
    }

    /// <summary>
    /// The undrawn commitment over the engine's own accrual periods. Interest and the commitment fee
    /// split a period at the same dates, so a day-count convention that is not additive across a split
    /// is disclosed once for both.
    /// </summary>
    internal static ArrangementCommitmentUtilization? Utilization(FinancialArrangementDefinition d, ContractualCashFlowContract contract,
        IBusinessDayCalendarSource? calendars, List<ArrangementDiagnostic> diagnostics)
    {
        var terms = d.DelayedDraw!;
        var end = terms.CommitmentTerminationDate;
        var draws = Advances(d);
        var reductions = Reductions(d);
        var stream = contract.Streams[0];
        IReadOnlyList<ContractualAccrualSegment> segments, whole;
        try
        {
            segments = ContractualCashFlowEngine.AccrualSegments(contract, stream, calendars, draws.Select(x => x.Date).Concat(reductions.Select(x => x.Date)).Append(end));
            whole = ContractualCashFlowEngine.AccrualSegments(contract, stream, calendars, []);
        }
        catch (ArgumentException ex)
        {
            diagnostics.Add(new("CommitmentScheduleRejected", ArrangementDiagnosticSeverity.Error, Field, ex.Message));
            return null;
        }
        var byPeriod = segments.GroupBy(s => s.PeriodId).ToDictionary(g => g.Key, g => g.ToArray(), StringComparer.Ordinal);
        var periods = new List<ArrangementCommitmentPeriod>(whole.Count);
        var opening = d.Principal;
        for (var i = 0; i < whole.Count; i++)
        {
            var period = whole[i];
            // A calendar can move the first accrual start or the last accrual end; movements outside
            // still belong to the first and last period, so the commitment always reconciles.
            bool Belongs(DateOnly date) => (i == 0 || date >= period.PeriodStart) && (i == whole.Count - 1 || date < period.PeriodEnd);
            var drawn = draws.Where(x => Belongs(x.Date)).Sum(x => x.Amount);
            var cancelled = reductions.Where(x => Belongs(x.Date)).Sum(x => x.Amount);
            var expired = Belongs(end) ? opening - drawn - cancelled : 0m;
            var own = byPeriod[period.PeriodId];
            periods.Add(new(period.PeriodId, period.PeriodStart, period.PeriodEnd, period.PaymentDate, opening, drawn, expired, opening - drawn - cancelled - expired,
                own.Select(s => new ArrangementUndrawnSegment(s.Start, s.End,
                    s.Start >= end ? 0m : d.Principal - draws.Where(x => x.Date <= s.Start).Sum(x => x.Amount)
                        - reductions.Where(x => x.Date <= s.Start).Sum(x => x.Amount), s.YearFraction)).ToArray())
            { Cancelled = cancelled });
            opening = periods[^1].ClosingUndrawn;
            var split = own.Sum(s => s.YearFraction);
            // 1e-12 of a year is far below a day, so only a real day-count difference is reported.
            if (Math.Abs(split - period.YearFraction) > 0.000000000001m)
                diagnostics.Add(new("SplitAccrualNotAdditive", ArrangementDiagnosticSeverity.Warning, "dayCount",
                    string.Create(CultureInfo.InvariantCulture, $"Under {d.DayCount}, splitting the {period.PeriodStart:yyyy-MM-dd} to {period.PeriodEnd:yyyy-MM-dd} period at its draw{(reductions.Length > 0 ? ", reduction" : "")} or termination dates gives a year fraction of {split:0.########} instead of {period.YearFraction:0.########}. ")
                    // A reduction never touches the outstanding balance, so interest does not split at it.
                    + (reductions.Length > 0
                        ? "Commitment fees use these split fractions; interest splits only where the outstanding balance or rate changes. Confirm the agreement's convention."
                        : "Interest and commitment fees use the split fractions; confirm the agreement's convention.")));
        }
        if ((d.Fees ?? []).Any(f => f.Kind == ArrangementFeeKind.Commitment) && whole.Any(p => p.PaymentDate < p.PeriodEnd))
            diagnostics.Add(new("FeePaidBeforeAccrualEnd", ArrangementDiagnosticSeverity.Unsupported, "fees", "Commitment fees require payment on or after the accrual end."));
        var total = draws.Sum(x => x.Amount);
        var totalCancelled = reductions.Sum(x => x.Amount);
        var utilization = new ArrangementCommitmentUtilization(d.Principal, total, d.Principal - total - totalCancelled, end, periods)
        { TotalCancelled = totalCancelled };
        if (!utilization.Reconciles)
            diagnostics.Add(new("CommitmentDoesNotReconcile", ArrangementDiagnosticSeverity.Error, Field,
                "Drawn, cancelled and expired amounts do not add back to the commitment, so nothing is shown."));
        return utilization;
    }

    /// <summary>Every advance in view as its own line, including one on the start date, signed against payments.</summary>
    internal static IEnumerable<ArrangementCashFlowLine> DrawdownLines(FinancialArrangementDefinition d, ContractualCashFlowResult result, DateOnly asOf, decimal sign)
    {
        if (d.DelayedDraw is null)
            yield break;
        const string Basis = "AssumedDraw";
        var initial = InitialPrincipal(d);
        if (initial != 0 && d.StartDate >= asOf)
            yield return new(d.StartDate, ArrangementCashFlowComponent.Drawdown, FinancialArrangementBuilder.StreamId, -sign * initial, null, null, 0m, initial, Basis);
        foreach (var e in result.Events.Where(e => e.AdvancedPrincipal != 0))
            yield return new(e.Date, ArrangementCashFlowComponent.Drawdown, FinancialArrangementBuilder.StreamId, -sign * e.AdvancedPrincipal, null, null,
                e.OpeningBalance, e.ClosingBalance, Basis);
    }

    /// <summary>
    /// Annual rate times undrawn commitment times year fraction, summed over each period's segments and
    /// rounded once to eight decimals, due on the loan's payment date for that period.
    /// </summary>
    internal static IEnumerable<ArrangementCashFlowLine> CommitmentFeeLines(FinancialArrangementDefinition d,
        ArrangementCommitmentUtilization? utilization, DateOnly asOf, decimal sign)
    {
        if (utilization is null)
            yield break;
        foreach (var fee in (d.Fees ?? []).Where(f => f.Kind == ArrangementFeeKind.Commitment))
        {
            foreach (var period in utilization.Periods.Where(p => p.PaymentDate >= asOf))
            {
                var stated = FinancialArrangementDatedTerms.AmountOn(fee, period.AccrualStart);
                var rate = FinancialArrangementBuilder.ToFraction(stated, d.RateUnit)!.Value;
                var available = period.Segments.Where(s => s.End <= utilization.CommitmentTerminationDate).ToArray();
                var weighted = available.Sum(s => s.Undrawn * s.YearFraction);
                var accrued = decimal.Round(rate * weighted, 8, MidpointRounding.AwayFromZero);
                if (accrued == 0)
                    continue;
                var fraction = available.Sum(s => s.YearFraction);
                yield return new(period.PaymentDate, ArrangementCashFlowComponent.Fee, fee.FeeId, sign * accrued, period.AccrualStart, available[^1].End,
                    null, null, nameof(ArrangementFeeBasis.AnnualRateOnUndrawnCommitment))
                {
                    FeeAccrual = new(period.PeriodId, stated, d.RateUnit!.Value, d.DayCount, fraction)
                    { AverageUndrawn = decimal.Round(weighted / fraction, 8, MidpointRounding.AwayFromZero) }
                };
            }
        }
    }

    internal static IEnumerable<string> Assumptions(FinancialArrangementDefinition d, ArrangementDelayedDrawTerms terms)
    {
        yield return string.Create(CultureInfo.InvariantCulture,
            $"Delayed draw: principal is the {d.Principal} total commitment. Assumed draws: {string.Join("; ", Advances(d).Select(x => string.Create(CultureInfo.InvariantCulture, $"{x.Amount} on {x.Date:yyyy-MM-dd}")))}. Each is the borrower's election, not an obligation, and accrues interest from its date.");
        yield return string.Create(CultureInfo.InvariantCulture,
            $"The undrawn commitment expires on {terms.CommitmentTerminationDate:yyyy-MM-dd}. Repaid principal cannot be drawn again. Weighted-average life is measured from the as-of date, not from each draw.");
        if ((d.Fees ?? []).Any(f => f?.Kind == ArrangementFeeKind.Commitment))
            yield return "Commitment fees accrue on the undrawn commitment, up to but excluding the termination date, using the loan's accrual periods, day count and payment dates. A draw reduces the undrawn amount from its own date.";
        if (FinancialArrangementEventFees.Assumption(d) is { } eventFees)
            yield return eventFees;
        if (Reductions(d) is { Length: > 0 } reductions)
            yield return string.Create(CultureInfo.InvariantCulture,
                $"Commitment reductions: {string.Join("; ", reductions.Select(x => string.Create(CultureInfo.InvariantCulture, $"{x.Amount} on {x.Date:yyyy-MM-dd} ({x.Reason?.Trim()})")))}. Each cancels undrawn commitment from its own date, moves no cash and cannot be reinstated. A fee stated as a percent of commitment stays on the original {d.Principal}.");
        if (d.Repayment is { Kind: ArrangementRepaymentKind.InterestOnlyThenEqualPrincipal })
            yield return "Equal repayments divide the total drawn over the payment dates after the interest-only periods; the final repayment absorbs cent rounding. If the borrower draws a different total, every repayment changes.";
    }

    // The wording without a reduction is retained in evidence packets, so it stays byte for byte.
    internal static ArrangementCapability Capability(FinancialArrangementDefinition d, bool calculated)
        => new(CapabilityName, calculated ? ArrangementSupportLevel.Partial : ArrangementSupportLevel.Unsupported,
            FinancialArrangementEventFees.HasEventFee(d)
                ? "Cash flows follow the stated draws, commitment reductions and the fees they trigger only. Draw or cancellation probability, revolving re-borrowing, "
                    + "draw conditions and accounting for the unfunded commitment and its fees are not determined."
                : d.DelayedDraw?.Reductions is null
                ? "Cash flows follow the stated draw schedule only. Draw probability, revolving re-borrowing, commitment reductions, draw conditions and "
                    + "accounting for the unfunded commitment are not determined."
                : "Cash flows follow the stated draws and commitment reductions only. Draw or cancellation probability, revolving re-borrowing, cancellation fees, "
                    + "draw conditions and accounting for the unfunded commitment are not determined.");

    /// <summary>
    /// Annual-compounded rate (Act/365F) at which the borrower's dated proceeds equal its dated payments.
    /// With several advances the usual one-advance argument for a single solution does not hold, so a rate
    /// is returned only when the borrower's cumulative net cash changes sign exactly once, from received to
    /// paid. That condition (Norstrøm) guarantees exactly one positive rate; otherwise there is no
    /// defensible single answer and null is returned.
    /// </summary>
    internal static decimal? EffectiveAnnualCost(FinancialArrangementPreview preview)
    {
        var start = preview.Definition.StartDate;
        var borrower = preview.Definition.Perspective == ArrangementPerspective.Borrower ? 1m : -1m;
        var flows = preview.CashFlows.GroupBy(l => l.Date).OrderBy(g => g.Key)
            .Select(g => (Years: (g.Key.DayNumber - start.DayNumber) / 365d, Net: g.Sum(l => borrower * l.Amount))).ToArray();
        decimal cumulative = 0m;
        int previous = 0, changes = 0, first = 0;
        foreach (var flow in flows)
        {
            cumulative += flow.Net;
            var current = Math.Sign(cumulative);
            if (current == 0)
                continue;
            if (first == 0)
                first = current;
            else if (current != previous)
                changes++;
            previous = current;
        }
        if (first <= 0 || changes != 1 || cumulative >= 0)
            return null;
        double Net(double rate) => flows.Sum(f => (double)f.Net / Math.Pow(1d + rate, f.Years));
        double low = 0d, high = 10d;
        if (Net(high) < 0)
            return null;
        for (var i = 0; i < 200 && high - low > 1e-14; i++)
        {
            var mid = (low + high) / 2d;
            if (Net(mid) < 0)
                low = mid;
            else
                high = mid;
        }
        return decimal.Round((decimal)((low + high) / 2d), 8, MidpointRounding.AwayFromZero);
    }

    /// <summary>
    /// Whether amounts dated or accruing after <paramref name="asOf"/> rest on the assumed draw schedule:
    /// while any commitment remains undrawn and available, the borrower can draw more, less or at another time.
    /// </summary>
    internal static bool DependsOnAssumedDraws(FinancialArrangementDefinition d, ArrangementCashFlowLine line, DateOnly asOf)
        => CanStillDraw(d, asOf) && line.Component switch
        {
            ArrangementCashFlowComponent.Drawdown => true,
            ArrangementCashFlowComponent.Principal => true,
            ArrangementCashFlowComponent.Interest => line.AccrualEnd is not { } end || end > asOf,
            ArrangementCashFlowComponent.Fee => FinancialArrangementEventFees.IsEventFeeLine(d, line)
                || (line.FeeAccrual?.AverageUndrawn is not null && line.AccrualEnd > asOf),
            _ => false
        };

    /// <summary>The commitment neither drawn nor cancelled before <paramref name="asOf"/> while it remains available; a movement dated that day is still an assumption.</summary>
    internal static decimal AvailableUndrawn(FinancialArrangementDefinition d, DateOnly asOf)
        => d.DelayedDraw is { } terms && asOf <= terms.CommitmentTerminationDate
            ? d.Principal - Advances(d).Where(x => x.Date < asOf).Sum(x => x.Amount) - Reductions(d).Where(x => x.Date < asOf).Sum(x => x.Amount)
            : 0m;

    /// <summary>The available commitment that no stated draw or reduction dated on or after <paramref name="asOf"/> uses.</summary>
    internal static decimal UnscheduledUndrawn(FinancialArrangementDefinition d, DateOnly asOf)
        => AvailableUndrawn(d, asOf) - Advances(d).Where(x => x.Date >= asOf).Sum(x => x.Amount) - Reductions(d).Where(x => x.Date >= asOf).Sum(x => x.Amount);

    private static bool CanStillDraw(FinancialArrangementDefinition d, DateOnly asOf) => AvailableUndrawn(d, asOf) > 0m;
}
