using Meridian.Contracts.Calendars;

namespace Meridian.Contracts.CashFlows.Arrangements;

/// <summary>One accrual period of an arrangement with the engine's own day-count fraction.</summary>
public sealed record ArrangementAccrualPeriod(DateOnly Start, DateOnly End, DateOnly PaymentDate, decimal YearFraction);

/// <summary>Accrual periods and accrued interest read from the shared engine, for consumers that measure between payment dates.</summary>
public static class FinancialArrangementAccruals
{
    /// <summary>The full schedule, or an empty list when the terms are not supported.</summary>
    public static IReadOnlyList<ArrangementAccrualPeriod> Periods(FinancialArrangementDefinition definition, IBusinessDayCalendarSource? calendars = null)
    {
        ArgumentNullException.ThrowIfNull(definition);
        if (FinancialArrangementBuilder.BuildEngineContract(definition, calendars).Contract is not { } contract)
            return [];
        try
        {
            return ContractualCashFlowEngine.AccrualSegments(contract, contract.Streams[0], calendars, [])
                .Select(s => new ArrangementAccrualPeriod(s.PeriodStart, s.PeriodEnd, s.PaymentDate, s.YearFraction)).ToArray();
        }
        catch (ArgumentException) { return []; }
    }

    /// <summary>
    /// Cash interest earned but not yet due on <paramref name="date"/>, signed like the preview. Each
    /// period's engine interest is apportioned by day count. Null when the balance or rate changes inside
    /// a running period, because the apportioned amount would then be wrong.
    /// </summary>
    public static decimal? AccruedInterest(FinancialArrangementPreview preview, DateOnly date, IBusinessDayCalendarSource? calendars = null)
    {
        ArgumentNullException.ThrowIfNull(preview);
        var d = preview.Definition;
        if (!preview.IsCalculated || FinancialArrangementBuilder.BuildEngineContract(d, calendars).Contract is not { } contract)
            return null;
        IReadOnlyList<ContractualAccrualSegment> segments;
        try
        { segments = ContractualCashFlowEngine.AccrualSegments(contract, contract.Streams[0], calendars, [date]); }
        catch (ArgumentException) { return null; }
        DateOnly[] changes = [.. FinancialArrangementDelayedDraw.Advances(d).Select(x => x.Date), .. (contract.Streams[0].PrincipalSchedule ?? []).Select(x => x.PaymentDate),
            .. (d.RateRevisions ?? []).Select(x => x.EffectiveDate), .. (d.Floating?.Fixings ?? []).Select(x => x.ResetDate)];
        // A formula repayment paid after its accrual end (a lag or an adjusted date) also moves the balance inside the next period.
        if (contract.Streams[0].Amortization is CashFlowAmortization.EqualPrincipal or CashFlowAmortization.LevelPayment)
            changes = [.. changes, .. segments.Select(s => s.PaymentDate)];
        var accrued = 0m;
        foreach (var period in segments.GroupBy(s => s.PeriodId))
        {
            var first = period.First();
            if (first.PeriodStart >= date || first.PaymentDate <= date)
                continue;
            if (changes.Any(change => change > first.PeriodStart && change < first.PeriodEnd))
                return null;
            var line = preview.CashFlows.Where(l => l.Component == ArrangementCashFlowComponent.Interest && l.Date == first.PaymentDate && l.AccrualStart == first.PeriodStart).Sum(l => l.Amount);
            var whole = period.Sum(s => s.YearFraction);
            if (whole > 0)
                accrued += line * period.Where(s => s.End <= date).Sum(s => s.YearFraction) / whole;
        }
        return decimal.Round(accrued, 8, MidpointRounding.AwayFromZero);
    }
}
