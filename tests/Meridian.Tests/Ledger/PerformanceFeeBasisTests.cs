using FluentAssertions;
using Meridian.Ledger;
using Xunit;
using DomainLedger = Meridian.Ledger.Ledger;

namespace Meridian.Tests.Ledger;

/// <summary>
/// Synthetic fund: 10,000,000 contributed on 2025-12-31, mark 10,000,000 at that close, fee 20%.
/// The fee base must move with performance only, never with capital.
/// </summary>
public sealed class PerformanceFeeBasisTests
{
    private const string Fund = "fund-basis";
    private static readonly DateOnly MarkDate = new(2025, 12, 31);
    private readonly DomainLedger _ledger = new();

    public PerformanceFeeBasisTests() => Post(MarkDate, (LedgerAccounts.Cash, 10_000_000m, 0m), (LedgerAccounts.InvestorCapitalFor("lp-1"), 0m, 10_000_000m));

    [Fact]
    public void Subscription_AfterTheMark_IsNotPerformance()
    {
        Post(new(2026, 1, 15), (LedgerAccounts.Cash, 1_000_000m, 0m), (LedgerAccounts.InvestorCapitalFor("lp-2"), 0m, 1_000_000m));

        var basis = Measure(new(2026, 1, 31));
        var fee = Fee(basis);

        basis.NetAssetsAsOf.Should().Be(11_000_000m);
        basis.CapitalMovementSinceMark.Should().Be(1_000_000m);
        basis.NavBeforeFee.Should().Be(10_000_000m);
        fee.PerformanceFee.Should().Be(0m, "contributed capital is not a gain");
    }

    [Fact]
    public void Gain_AndSubscription_ChargesTheGainOnly()
    {
        Post(new(2026, 1, 10), (LedgerAccounts.Cash, 500_000m, 0m), (LedgerAccounts.RealizedGain, 0m, 500_000m));
        Post(new(2026, 1, 15), (LedgerAccounts.Cash, 1_000_000m, 0m), (LedgerAccounts.InvestorCapitalFor("lp-2"), 0m, 1_000_000m));

        Fee(Measure(new(2026, 1, 31))).PerformanceFee.Should().Be(100_000m, "20% of the 500,000 gain");
    }

    [Fact]
    public void Redemption_AfterAGain_DoesNotReduceTheFee()
    {
        Post(new(2026, 1, 10), (LedgerAccounts.Cash, 1_000_000m, 0m), (LedgerAccounts.RealizedGain, 0m, 1_000_000m));
        Post(new(2026, 1, 20), (LedgerAccounts.InvestorCapitalFor("lp-1"), 2_000_000m, 0m), (LedgerAccounts.Cash, 0m, 2_000_000m));

        var basis = Measure(new(2026, 1, 31));

        basis.CapitalMovementSinceMark.Should().Be(-2_000_000m);
        Fee(basis).PerformanceFee.Should().Be(200_000m);
    }

    [Fact]
    public void LossYear_ThenRecovery_ChargesOnlyAboveTheMark()
    {
        Post(new(2026, 6, 30), (LedgerAccounts.RealizedLoss, 2_000_000m, 0m), (LedgerAccounts.Cash, 0m, 2_000_000m));
        Fee(Measure(new(2026, 12, 31))).PerformanceFee.Should().Be(0m);

        Post(new(2027, 6, 30), (LedgerAccounts.Cash, 1_500_000m, 0m), (LedgerAccounts.RealizedGain, 0m, 1_500_000m));
        Fee(Measure(new(2027, 6, 30))).PerformanceFee.Should().Be(0m, "still 500,000 below the mark");

        Post(new(2027, 9, 30), (LedgerAccounts.Cash, 1_000_000m, 0m), (LedgerAccounts.RealizedGain, 0m, 1_000_000m));
        Fee(Measure(new(2027, 9, 30))).PerformanceFee.Should().Be(100_000m, "20% of the 500,000 above the mark");
    }

    [Fact]
    public void Crystallization_RollsTheMarkForward_AndAFallLaterDoesNotReverseIt()
    {
        Post(new(2026, 6, 30), (LedgerAccounts.Cash, 1_000_000m, 0m), (LedgerAccounts.RealizedGain, 0m, 1_000_000m));
        var basis = Measure(new(2026, 12, 31));
        var crystallized = Fee(basis, crystallize: true);
        crystallized.PerformanceFee.Should().Be(200_000m);
        var next = PerformanceFeeBasis.MarkAfterCrystallization(basis, crystallized.PerformanceFee);
        next.Should().Be(10_800_000m);
        Post(new(2026, 12, 31), PerformanceFeeBasis.CrystallizationTags(Fund),
            (LedgerAccounts.PerformanceFeeExpenseFor(Fund), 200_000m, 0m), (LedgerAccounts.PerformanceFeePayableFor(Fund), 0m, 200_000m));

        var mark = PerformanceFeeBasis.CurrentMark(_ledger, Fund, 10_000_000m, MarkDate, new(2027, 3, 31));
        mark.HighWaterMark.Should().Be(10_800_000m);
        mark.MarkDate.Should().Be(new DateOnly(2026, 12, 31));
        mark.JournalEntryId.Should().NotBeNull();

        Post(new(2027, 2, 15), (LedgerAccounts.RealizedLoss, 300_000m, 0m), (LedgerAccounts.Cash, 0m, 300_000m));
        var after = PerformanceFeeBasis.Measure(_ledger, mark, new(2027, 3, 31), 0m);
        after.NetAssetsAtMark.Should().Be(10_800_000m);
        after.FeeAccruedSinceMark.Should().Be(0m, "the crystallized fee belongs to the earlier mark");
        Fee(after, mark).PerformanceFee.Should().Be(0m);
    }

    [Fact]
    public void ReversedCrystallization_LeavesTheEarlierMark()
    {
        Post(new(2026, 12, 31), PerformanceFeeBasis.CrystallizationTags(Fund),
            (LedgerAccounts.PerformanceFeeExpenseFor(Fund), 200_000m, 0m), (LedgerAccounts.PerformanceFeePayableFor(Fund), 0m, 200_000m));
        var crystallization = _ledger.Journal[^1].JournalEntryId;
        Post(new(2027, 1, 5), new Dictionary<string, string> { [LedgerJournalReversal.ReversalOfTag] = crystallization.ToString("D") },
            (LedgerAccounts.PerformanceFeePayableFor(Fund), 200_000m, 0m), (LedgerAccounts.PerformanceFeeExpenseFor(Fund), 0m, 200_000m));

        var mark = PerformanceFeeBasis.CurrentMark(_ledger, Fund, 10_000_000m, MarkDate, new(2027, 3, 31));

        mark.Should().Be(new PerformanceFeeMark(10_000_000m, MarkDate, null));
    }

    [Fact]
    public void AccrualReversal_FromACrystallizingSchedule_NeverLowersTheMark()
    {
        // November is 1,000,000 up and accrues 200,000. The year ends at 9,000,000, so the
        // crystallizing occurrence only takes the accrual back: no fee was crystallized.
        Post(new(2026, 11, 15), (LedgerAccounts.Cash, 1_000_000m, 0m), (LedgerAccounts.RealizedGain, 0m, 1_000_000m));
        PostFee(new(2026, 11, 30), 200_000m);
        Post(new(2026, 12, 15), (LedgerAccounts.RealizedLoss, 2_000_000m, 0m), (LedgerAccounts.Cash, 0m, 2_000_000m));
        PostFee(new(2026, 12, 31), -200_000m, PerformanceFeeBasis.CrystallizationTags(Fund));

        Measure(new(2027, 3, 31)).Mark.Should().Be(new PerformanceFeeMark(10_000_000m, MarkDate, null), "the mark must not fall to 9,000,000");

        Post(new(2027, 6, 15), (LedgerAccounts.Cash, 1_000_000m, 0m), (LedgerAccounts.RealizedGain, 0m, 1_000_000m));
        Fee(Measure(new(2027, 6, 30))).PerformanceFee.Should().Be(0m, "recovering to 10,000,000 is not a new gain");
    }

    [Fact]
    public void PartialAccrualReversal_ThatLeavesAFee_StillCrystallizes()
    {
        // 200,000 accrued in November; the year ends 600,000 up, so 120,000 is due and 80,000 goes back.
        Post(new(2026, 11, 15), (LedgerAccounts.Cash, 1_000_000m, 0m), (LedgerAccounts.RealizedGain, 0m, 1_000_000m));
        PostFee(new(2026, 11, 30), 200_000m);
        Post(new(2026, 12, 15), (LedgerAccounts.RealizedLoss, 400_000m, 0m), (LedgerAccounts.Cash, 0m, 400_000m));
        PostFee(new(2026, 12, 31), -80_000m, PerformanceFeeBasis.CrystallizationTags(Fund));

        var mark = Measure(new(2027, 3, 31)).Mark;

        mark.HighWaterMark.Should().Be(10_480_000m, "10,600,000 less the 120,000 crystallized");
        mark.MarkDate.Should().Be(new DateOnly(2026, 12, 31));
    }

    [Fact]
    public void WorkbenchReversal_OfACrystallization_LeavesTheEarlierMark_AndNeverSetsOne()
    {
        Post(new(2026, 6, 30), (LedgerAccounts.Cash, 1_000_000m, 0m), (LedgerAccounts.RealizedGain, 0m, 1_000_000m));
        PostFee(new(2026, 12, 31), 200_000m, PerformanceFeeBasis.CrystallizationTags(Fund));
        // A workbench reversal keeps the original's tags and names it only as its source journal.
        PostFee(new(2027, 1, 5), -200_000m, Correction(_ledger.Journal[^1].JournalEntryId));

        var basis = Measure(new(2027, 3, 31));

        basis.Mark.Should().Be(new PerformanceFeeMark(10_000_000m, MarkDate, null));
        Fee(basis).PerformanceFee.Should().Be(200_000m, "the fee is due again on the 1,000,000 gain");
    }

    [Fact]
    public void WorkbenchReversal_ThatIsItselfReversed_ReinstatesTheCrystallization()
    {
        Post(new(2026, 6, 30), (LedgerAccounts.Cash, 1_000_000m, 0m), (LedgerAccounts.RealizedGain, 0m, 1_000_000m));
        PostFee(new(2026, 12, 31), 200_000m, PerformanceFeeBasis.CrystallizationTags(Fund));
        PostFee(new(2027, 1, 5), -200_000m, Correction(_ledger.Journal[^1].JournalEntryId));
        PostFee(new(2027, 1, 6), 200_000m, Correction(_ledger.Journal[^1].JournalEntryId));

        var mark = Measure(new(2027, 3, 31)).Mark;

        mark.HighWaterMark.Should().Be(10_800_000m);
        mark.MarkDate.Should().Be(new DateOnly(2026, 12, 31));
    }

    [Fact]
    public void WorkbenchRebook_OfACrystallization_KeepsItsDate()
    {
        // The rebook on 20 January raises the 200,000 fee by 10,000. January's 500,000 gain was never
        // charged, so the correction must not move the mark past it.
        Post(new(2026, 6, 30), (LedgerAccounts.Cash, 1_000_000m, 0m), (LedgerAccounts.RealizedGain, 0m, 1_000_000m));
        PostFee(new(2026, 12, 31), 200_000m, PerformanceFeeBasis.CrystallizationTags(Fund));
        var crystallization = _ledger.Journal[^1].JournalEntryId;
        Post(new(2027, 1, 10), (LedgerAccounts.Cash, 500_000m, 0m), (LedgerAccounts.RealizedGain, 0m, 500_000m));
        PostFee(new(2027, 1, 20), 10_000m, Correction(crystallization));

        var mark = Measure(new(2027, 3, 31)).Mark;

        mark.Should().Be(new PerformanceFeeMark(10_800_000m, new(2026, 12, 31), crystallization));
    }

    [Fact]
    public void RateHurdle_AccruesOnTheMark_ByTheDayCount()
    {
        Post(new(2026, 12, 31), (LedgerAccounts.Cash, 1_000_000m, 0m), (LedgerAccounts.RealizedGain, 0m, 1_000_000m));

        var basis = PerformanceFeeBasis.Measure(_ledger, new(10_000_000m, MarkDate, null), new(2026, 12, 31), 0m,
            hurdleRate: 0.08m, yearBasisDays: 365, currency: "USD");

        basis.Hurdle.Should().Be(800_000m, "8% on 10,000,000 for 365/365 days");
        Fee(basis).PerformanceFee.Should().Be(40_000m, "20% of the 200,000 above the hurdle");
    }

    [Fact]
    public void RateHurdle_WithoutADayCount_IsRefused()
    {
        var act = () => PerformanceFeeBasis.Measure(_ledger, new(10_000_000m, MarkDate, null), new(2026, 1, 31), 0m, hurdleRate: 0.08m);

        act.Should().Throw<InvalidOperationException>().WithMessage("*yearBasisDays*");
    }

    [Theory]
    [InlineData(20251231, 2025, 12, 31)]
    [InlineData(20240229, 2024, 2, 29)]
    public void DateTerm_ReadsYearMonthDay(int term, int year, int month, int day)
        => PerformanceFeeBasis.ParseDateTerm(term, "highWaterMarkDate").Should().Be(new DateOnly(year, month, day));

    [Theory]
    [InlineData(20230229)]
    [InlineData(2025123)]
    [InlineData(20251231.5)]
    public void DateTerm_ThatIsNotADate_IsRefused(double term)
    {
        var act = () => PerformanceFeeBasis.ParseDateTerm((decimal)term, "highWaterMarkDate");

        act.Should().Throw<InvalidOperationException>().WithMessage("*yyyyMMdd*");
    }

    [Fact]
    public void Fee_InAZeroDecimalCurrency_RoundsToWholeUnits()
    {
        var result = FundEconomicsJournalFactory.BuildPerformanceFeeAccrualDraft(Fund, 10_000_002.6m, 10_000_000m, 0m, 0.20m, false,
            new(2026, 1, 31), DateTimeOffset.UnixEpoch, "2026-01", currency: "JPY");

        result.PerformanceFee.Should().Be(1m, "20% of 2.6 yen is 0.52, which is one whole yen");
        result.Draft!.TotalDebits.Should().Be(1m);
    }

    private PerformanceFeeBasisResult Measure(DateOnly asOf)
        => PerformanceFeeBasis.Measure(_ledger, PerformanceFeeBasis.CurrentMark(_ledger, Fund, 10_000_000m, MarkDate, asOf), asOf, 0m);

    private static PerformanceFeeAccrualDraftResult Fee(PerformanceFeeBasisResult basis, PerformanceFeeMark? mark = null, bool crystallize = false)
        => FundEconomicsJournalFactory.BuildPerformanceFeeAccrualDraft(Fund, basis.NavBeforeFee, (mark ?? basis.Mark).HighWaterMark, basis.Hurdle,
            0.20m, crystallize, basis.AsOf, DateTimeOffset.UnixEpoch, "period", alreadyAccrued: Math.Max(0m, basis.FeeAccruedSinceMark), currency: "USD");

    // Positive books a fee, negative takes one back.
    private void PostFee(DateOnly date, decimal amount, IReadOnlyDictionary<string, string>? tags = null)
        => Post(date, tags, (LedgerAccounts.PerformanceFeeExpenseFor(Fund), Math.Max(amount, 0m), Math.Max(-amount, 0m)),
            (LedgerAccounts.PerformanceFeePayableFor(Fund), Math.Max(-amount, 0m), Math.Max(amount, 0m)));

    private static Dictionary<string, string> Correction(Guid source)
        => new(PerformanceFeeBasis.CrystallizationTags(Fund)) { ["sourceJournalEntryId"] = source.ToString("D") };

    private void Post(DateOnly date, params (LedgerAccount account, decimal debit, decimal credit)[] lines) => Post(date, null, lines);

    private void Post(DateOnly date, IReadOnlyDictionary<string, string>? tags, params (LedgerAccount account, decimal debit, decimal credit)[] lines)
        => _ledger.PostLines(new DateTimeOffset(date.ToDateTime(new TimeOnly(12, 0)), TimeSpan.Zero), $"Seeded {date:yyyy-MM-dd}", lines,
            tags is null ? null : new JournalEntryMetadata(Tags: tags));
}
