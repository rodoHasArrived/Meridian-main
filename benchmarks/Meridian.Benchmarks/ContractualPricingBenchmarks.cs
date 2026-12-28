using BenchmarkDotNet.Attributes;
using Meridian.Contracts.DirectLending;
using Meridian.Contracts.Ledger;
using Meridian.Contracts.SecurityMaster.Schedules;
using Meridian.FSharp.DirectLending.Aggregates;
using Meridian.FSharp.Pricing;

namespace Meridian.Benchmarks;

/// <summary>Matched ACT/360 amounts on a regular grid, plus an American mark with and without sensitivity bumps.</summary>
[MemoryDiagnoser]
public class ContractualPricingBenchmarks
{
    private static readonly DateOnly Start = new(2026, 1, 1);
    private readonly DirectLendingTermsDto _legacy = new(
        Start, Start.AddYears(10), 1_000_000m, CurrencyCode.USD, RateTypeKind.Fixed,
        0.06m, null, null, null, null, DayCountBasis.Act360, PaymentFrequency.Monthly,
        AmortizationType.Bullet, null, null, true, null);
    private readonly LoanServicingStateDto _state = new(
        Guid.Empty, LoanStatus.Active, 1_000_000m, 1_000_000m, 0,
        new OutstandingBalancesDto(1_000_000m, 0, 0, 0, 0), [], null, null, null, 1, [], []);
    private readonly PostDailyAccrualRequest _request = new(Start);
    private readonly OptionSpec _call = new(OptionKind.Call, 100, 95, 0.04, 0.06, 0.2, 90 / 365d);
    private DirectLendingTermsDto _terms = null!;

    [GlobalSetup]
    public void Check()
    {
        _terms = _legacy with { AccrualFormulaVersion = 2, ProjectionVersion = 2 };
        var original = LegacyProjection();
        var revised = ContractualProjection();
        if (original.Length != 120 || !original.SequenceEqual(revised) ||
            LegacyAccrual().Entry.InterestAmount != ContractualAccrual().Entry.InterestAmount ||
            AmericanWithGreeks() != AmericanMark())
            throw new InvalidOperationException("Financial benchmark outputs differ.");
    }

    [Benchmark]
    public DailyAccrualDecision LegacyAccrual() => DirectLendingAggregateInterop.PostDailyAccrual(_state, _legacy, _request);

    [Benchmark]
    public DailyAccrualDecision ContractualAccrual() => DirectLendingAggregateInterop.PostDailyAccrual(_state, _terms, _request);

    // Matched numerical output only. Neither side includes DTO construction, serialization or database I/O.
    [Benchmark]
    public LoanPayment[] LegacyProjection()
    {
        var start = Start;
        var payments = new List<LoanPayment>();
        foreach (var next in ScheduleGenerator.RollDates(Start, ScheduleTenor.Months(1), ScheduleAnchorMode.Compounded).Skip(1))
        {
            var due = next < _legacy.MaturityDate ? next : _legacy.MaturityDate;
            int days = due.DayNumber - start.DayNumber;
            var principal = _state.Balances.PrincipalOutstanding;
            var rate = _legacy.FixedAnnualRate!.Value;
            payments.Add(new(start, due, principal, rate,
                LedgerCurrencyRounding.RoundCurrency(principal * rate * days / 360m, "USD"),
                due == _legacy.MaturityDate ? principal : 0m, days / 360m));
            if (due == _legacy.MaturityDate)
                break;
            start = due;
        }
        return payments.ToArray();
    }

    [Benchmark]
    public LoanPayment[] ContractualProjection() => ContractualLoan.Project(_terms, _state, Start);

    [Benchmark]
    public (double Price, double Delta) AmericanWithGreeks()
    {
        var value = BinomialTree.American(_call, 128);
        return (value.Price, value.Delta);
    }

    [Benchmark]
    public (double Price, double Delta) AmericanMark() => OptionPricing.Mark(_call, 128);

    [Benchmark]
    public (double Price, double Delta) EuropeanMark() => OptionPricing.Mark(_call, 0);
}
