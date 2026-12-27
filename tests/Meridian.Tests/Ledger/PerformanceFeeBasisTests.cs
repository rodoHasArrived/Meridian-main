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
    public void CrystallizationWithNothingLeftToAccrue_SetsTheMark_AndTheNextYearIsChargedFromIt()
    {
        // The December accrual booked the whole 200,000, so the year-end occurrence posted no journal.
        Post(new(2026, 6, 30), (LedgerAccounts.Cash, 1_000_000m, 0m), (LedgerAccounts.RealizedGain, 0m, 1_000_000m));
        PostFee(new(2026, 12, 31), 200_000m);
        DateOnly[] settled = [new(2026, 12, 31)];

        Settled(new(2027, 1, 31), settled).Mark.Should().Be(new PerformanceFeeMark(10_800_000m, new(2026, 12, 31), null));

        Post(new(2027, 2, 15), (LedgerAccounts.RealizedLoss, 300_000m, 0m), (LedgerAccounts.Cash, 0m, 300_000m));
        var loss = Settled(new(2027, 3, 31), settled);
        loss.FeeAccruedSinceMark.Should().Be(0m);
        Fee(loss).Draft.Should().BeNull("a later loss does not take the crystallized fee back");

        // 2027 ends 500,000 above the 10,800,000 mark: 100,000 of fee, and the mark moves to 11,200,000.
        Post(new(2027, 11, 15), (LedgerAccounts.Cash, 800_000m, 0m), (LedgerAccounts.RealizedGain, 0m, 800_000m));
        Fee(Settled(new(2027, 12, 31), settled)).PerformanceFee.Should().Be(100_000m);
        PostFee(new(2027, 12, 31), 100_000m);
        Settled(new(2028, 1, 31), [.. settled, new(2027, 12, 31)]).Mark.Should().Be(new PerformanceFeeMark(11_200_000m, new(2027, 12, 31), null));
    }

    [Fact]
    public void CrystallizationWithoutAJournal_NeverMovesTheMark_WhenNoFeeIsBooked()
    {
        // 200,000 accrued in November and taken back in December at 9,000,000.
        Post(new(2026, 11, 15), (LedgerAccounts.Cash, 1_000_000m, 0m), (LedgerAccounts.RealizedGain, 0m, 1_000_000m));
        PostFee(new(2026, 11, 30), 200_000m);
        Post(new(2026, 12, 15), (LedgerAccounts.RealizedLoss, 2_000_000m, 0m), (LedgerAccounts.Cash, 0m, 2_000_000m));
        PostFee(new(2026, 12, 31), -200_000m);

        Settled(new(2027, 3, 31), [new(2026, 12, 31)]).Mark.Should().Be(new PerformanceFeeMark(10_000_000m, MarkDate, null));
    }

    [Fact]
    public void CrystallizationWithoutAJournal_FallsAway_WhenAnAccrualItSettledIsReversedLater()
    {
        Post(new(2026, 6, 30), (LedgerAccounts.Cash, 1_000_000m, 0m), (LedgerAccounts.RealizedGain, 0m, 1_000_000m));
        PostFee(new(2026, 11, 30), 100_000m);
        PostFee(new(2026, 12, 31), 100_000m);
        PostFee(new(2027, 1, 5), -100_000m, new Dictionary<string, string>
        { [LedgerJournalReversal.ReversalOfTag] = _ledger.Journal[^1].JournalEntryId.ToString("D") });

        var basis = Settled(new(2027, 1, 31), [new(2026, 12, 31)]);

        basis.Mark.Should().Be(new PerformanceFeeMark(10_000_000m, MarkDate, null));
        Fee(basis).PeriodAccrual.Should().Be(100_000m, "200,000 is due on the 1,000,000 gain and 100,000 is still booked");
    }

    [Fact]
    public void CrystallizationWithoutAJournal_FallsAway_WhenAnAccrualItSettledIsRebookedLower_AndStandsWhenTheReversalIsUndone()
    {
        Post(new(2026, 6, 30), (LedgerAccounts.Cash, 1_000_000m, 0m), (LedgerAccounts.RealizedGain, 0m, 1_000_000m));
        PostFee(new(2026, 12, 31), 200_000m);
        var accrual = _ledger.Journal[^1].JournalEntryId;
        SettledCrystallization[] settled = [new(new(2026, 12, 31), new(200_000m, MarkDate, true))];
        // A workbench rebook posts the difference and names the original as its source.
        PostFee(new(2027, 1, 5), -50_000m, Correction(accrual));

        var rebooked = SettledFees(new(2027, 1, 31), settled);
        rebooked.Mark.MarkDate.Should().Be(MarkDate);
        Fee(rebooked).PeriodAccrual.Should().Be(50_000m);

        PostFee(new(2027, 1, 6), 50_000m, Correction(_ledger.Journal[^1].JournalEntryId));
        SettledFees(new(2027, 1, 31), settled).Mark.Should().Be(new PerformanceFeeMark(10_800_000m, new(2026, 12, 31), null));
        SettledFees(new(2027, 1, 4), settled).Mark.MarkDate.Should().Be(new DateOnly(2026, 12, 31), "neither correction was posted by then");
    }

    [Fact]
    public void LaterCrystallization_FallsAwayWithTheOneItWasMeasuredFrom()
    {
        // 2026 and 2027 each earned a fee that was already accrued at year end.
        Post(new(2026, 6, 30), (LedgerAccounts.Cash, 1_000_000m, 0m), (LedgerAccounts.RealizedGain, 0m, 1_000_000m));
        PostFee(new(2026, 11, 30), 100_000m);
        PostFee(new(2026, 12, 31), 100_000m);
        var accrual = _ledger.Journal[^1].JournalEntryId;
        Post(new(2027, 6, 30), (LedgerAccounts.Cash, 500_000m, 0m), (LedgerAccounts.RealizedGain, 0m, 500_000m));
        PostFee(new(2027, 12, 31), 100_000m);
        SettledCrystallization[] settled = [new(new(2026, 12, 31), new(200_000m, MarkDate, true)), new(new(2027, 12, 31), new(100_000m, new(2026, 12, 31), false))];
        SettledFees(new(2028, 1, 31), settled).Mark.Should().Be(new PerformanceFeeMark(11_200_000m, new(2027, 12, 31), null));

        // Dated back into 2026, so 2027 alone still looks complete.
        PostFee(new(2026, 12, 31), -100_000m, Correction(accrual));

        var basis = SettledFees(new(2028, 1, 31), settled);
        basis.Mark.MarkDate.Should().Be(MarkDate);
        Fee(basis).PeriodAccrual.Should().Be(100_000m, "300,000 is due on 1,500,000 and 200,000 is booked");
    }

    [Fact]
    public void MarkBeforeTheBooksOpen_IsHeld_AndTheOpeningBalanceDateGivesTheFee()
    {
        var books = Books(new(2026, 1, 1), 10_000_000m);
        PostTo(books, new(2026, 1, 20), "Gain", (LedgerAccounts.Cash, 1_000_000m, 0m), (LedgerAccounts.RealizedGain, 0m, 1_000_000m));
        DateOnly asOf = new(2026, 1, 31);

        var guess = () => PerformanceFeeBasis.Measure(books, PerformanceFeeBasis.CurrentMark(books, Fund, 10_000_000m, MarkDate, asOf), asOf, 0m);

        guess.Should().Throw<InvalidOperationException>().WithMessage("*holds no journal by the close of 2025-12-31*'openingBalanceDate' as 20260101*");
        var basis = Opened(books, 10_000_000m, new(2026, 1, 1), asOf);
        basis.NetAssetsAtMark.Should().Be(10_000_000m);
        Fee(basis).PerformanceFee.Should().Be(200_000m, "20% of the 1,000,000 earned");
        // Below the mark at opening: 1,000,000 of income only recovers it.
        Fee(Opened(books, 11_000_000m, new(2026, 1, 1), asOf)).PerformanceFee.Should().Be(0m);
    }

    [Fact]
    public void MarkBeforeTheBooksOpen_CountsTheGainMadeInBetween_AndRunsTheHurdleFromTheMark()
    {
        // The mark is 10,000,000 at 31 December; the books open on 1 July at 10,600,000.
        var books = Books(new(2026, 7, 1), 10_600_000m);
        PostTo(books, new(2026, 10, 1), "Gain", (LedgerAccounts.Cash, 400_000m, 0m), (LedgerAccounts.RealizedGain, 0m, 400_000m));

        var basis = Opened(books, 10_000_000m, new(2026, 7, 1), new(2026, 12, 31), hurdleRate: 0.08m);

        basis.NavBeforeFee.Should().Be(11_000_000m);
        basis.Hurdle.Should().Be(800_000m, "365 days on the mark, not the 183 since the books opened");
        Fee(basis).PerformanceFee.Should().Be(40_000m);
    }

    [Fact]
    public void OpeningBalancePostedAfterTheMark_WithOnlyPartOfTheBooksBeforeIt_IsHeld()
    {
        var books = Books(new(2025, 12, 15), 1_000m);
        PostTo(books, new(2026, 1, 1), "Opening balances from Broker account 1", (LedgerAccounts.Cash, 9_999_000m, 0m), (LedgerAccounts.InvestorCapitalFor("lp-1"), 0m, 9_999_000m));
        PostTo(books, new(2026, 1, 20), "Gain", (LedgerAccounts.Cash, 1_000_000m, 0m), (LedgerAccounts.RealizedGain, 0m, 1_000_000m));
        DateOnly asOf = new(2026, 1, 31);

        var guess = () => PerformanceFeeBasis.Measure(books, new(10_000_000m, MarkDate, null), asOf, 0m);

        guess.Should().Throw<InvalidOperationException>().WithMessage("*opening balance was posted after it, on 2026-01-01*20260101*");
        Fee(Opened(books, 10_000_000m, new(2026, 1, 1), asOf)).PerformanceFee.Should().Be(200_000m);
        // Stating the mark date itself says the books were complete by then: the import is capital.
        Fee(Opened(books, 10_000_000m, MarkDate, asOf)).PerformanceFee.Should().Be(0m);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void BooksOpenedOverSeveralDays_NameTheLastDay_AndAnEarlierDateIsHeld(bool describedAsOpening)
    {
        var books = new DomainLedger();
        void Open(DateOnly date, decimal amount, string account) => PostTo(books, date, $"Opening balances from Broker account {account}",
            (LedgerAccounts.Cash, amount, 0m), (LedgerAccounts.InvestorCapitalFor("lp-1"), 0m, amount));
        if (describedAsOpening)
            Open(new(2026, 1, 1), 4_000_000m, "1");
        else
            PostTo(books, new(2026, 1, 1), "Contributed capital", (LedgerAccounts.Cash, 4_000_000m, 0m), (LedgerAccounts.InvestorCapitalFor("lp-1"), 0m, 4_000_000m));
        Open(new(2026, 1, 5), 6_000_000m, "2");
        PostTo(books, new(2026, 1, 20), "Gain", (LedgerAccounts.Cash, 1_000_000m, 0m), (LedgerAccounts.RealizedGain, 0m, 1_000_000m));
        DateOnly asOf = new(2026, 1, 31);

        var unstated = () => PerformanceFeeBasis.Measure(books, new(10_000_000m, MarkDate, null), asOf, 0m);
        var firstDay = () => Opened(books, 10_000_000m, new(2026, 1, 1), asOf);

        unstated.Should().Throw<InvalidOperationException>().WithMessage("*'openingBalanceDate' as 20260105*");
        firstDay.Should().Throw<InvalidOperationException>("4,000,000 would hide a 200,000 fee").WithMessage("*4000000.00*2026-01-01*'openingBalanceDate' as 20260105*");
        Fee(Opened(books, 10_000_000m, new(2026, 1, 5), asOf)).PerformanceFee.Should().Be(200_000m);
    }

    [Fact]
    public void BooksThatReachTheMarkOnTheirFirstDay_NameThatDay_WhenAFurtherAccountIsImported()
    {
        // The fund opens at its 10,000,000 mark. The 3,000,000 imported on 10 January is new capital, not a gain.
        var books = Books(new(2026, 1, 1), 10_000_000m);
        PostTo(books, new(2026, 1, 10), "Opening balances from Broker account 2", (LedgerAccounts.Cash, 3_000_000m, 0m), (LedgerAccounts.InvestorCapitalFor("lp-2"), 0m, 3_000_000m));
        DateOnly asOf = new(2026, 1, 31);

        var unstated = () => PerformanceFeeBasis.Measure(books, new(10_000_000m, MarkDate, null), asOf, 0m);

        unstated.Should().Throw<InvalidOperationException>().Which.Message.Should().Contain("'openingBalanceDate' as 20260101").And.NotContain("20260110", "that day charges 600,000 on no performance");
        Fee(Opened(books, 10_000_000m, new(2026, 1, 1), asOf)).PerformanceFee.Should().Be(0m);
    }

    [Fact]
    public void BooksCompletedOverSeveralDays_NameTheDayTheyReachTheMark_NotALaterImport()
    {
        var books = new DomainLedger();
        foreach (var (day, amount) in new[] { (1, 4_000_000m), (5, 6_000_000m), (10, 3_000_000m) })
            PostTo(books, new(2026, 1, day), $"Opening balances from Broker account {day}", (LedgerAccounts.Cash, amount, 0m), (LedgerAccounts.InvestorCapitalFor("lp-1"), 0m, amount));
        DateOnly asOf = new(2026, 1, 31);

        foreach (var act in new Action[] { () => PerformanceFeeBasis.Measure(books, new(10_000_000m, MarkDate, null), asOf, 0m), () => Opened(books, 10_000_000m, new(2026, 1, 1), asOf) })
            act.Should().Throw<InvalidOperationException>().Which.Message.Should().Contain("'openingBalanceDate' as 20260105").And.NotContain("20260110");
        Fee(Opened(books, 10_000_000m, new(2026, 1, 5), asOf)).PerformanceFee.Should().Be(0m);
    }

    [Fact]
    public void BooksOpenedBelowTheMark_NameBothDays_AndWhenEachApplies()
    {
        // 10,000,000 opened below a 12,000,000 mark. The ledger cannot tell whether the later 3,000,000 was part of the fund at the mark.
        var books = Books(new(2026, 1, 1), 10_000_000m);
        PostTo(books, new(2026, 1, 10), "Opening balances from Broker account 2", (LedgerAccounts.Cash, 3_000_000m, 0m), (LedgerAccounts.InvestorCapitalFor("lp-2"), 0m, 3_000_000m));
        DateOnly first = new(2026, 1, 1), asOf = new(2026, 1, 31);

        var unstated = () => PerformanceFeeBasis.Measure(books, new(12_000_000m, MarkDate, null), asOf, 0m);

        unstated.Should().Throw<InvalidOperationException>().WithMessage("*'openingBalanceDate' as 20260110*new capital*'highWaterMarkDate' and 'openingBalanceDate' both as 20260101*");
        Fee(Opened(books, 12_000_000m, new(2026, 1, 10), asOf)).PerformanceFee.Should().Be(200_000m);
        Fee(PerformanceFeeBasis.Measure(books, PerformanceFeeBasis.CurrentMark(books, Fund, 12_000_000m, first, asOf, openingBalanceDate: first), asOf, 0m)).PerformanceFee.Should().Be(0m);
    }

    [Theory]
    [InlineData(null)]
    [InlineData(1)]
    [InlineData(7)]
    public void BooksOpenedBelowTheMarkOverSeveralDays_NameEveryDayTheyMayHaveBeenComplete(int? stated)
    {
        // The books were complete at 10,000,000 on 5 January; the 3,000,000 in February is new capital.
        var books = new DomainLedger();
        foreach (var (date, amount) in new[] { (new DateOnly(2026, 1, 1), 4_000_000m), (new DateOnly(2026, 1, 5), 6_000_000m), (new DateOnly(2026, 2, 10), 3_000_000m) })
            PostTo(books, date, "Opening balances from Broker account", (LedgerAccounts.Cash, amount, 0m), (LedgerAccounts.InvestorCapitalFor("lp-1"), 0m, amount));
        DateOnly complete = new(2026, 1, 5), asOf = new(2026, 2, 28);

        var act = () => stated is { } day ? Opened(books, 12_000_000m, new(2026, 1, day), asOf) : PerformanceFeeBasis.Measure(books, new(12_000_000m, MarkDate, null), asOf, 0m);

        act.Should().Throw<InvalidOperationException>().WithMessage("*'openingBalanceDate' as 20260210*new capital*both as that day: 20260101, 20260105*");
        Fee(PerformanceFeeBasis.Measure(books, PerformanceFeeBasis.CurrentMark(books, Fund, 12_000_000m, complete, asOf, openingBalanceDate: complete), asOf, 0m)).PerformanceFee.Should().Be(0m);
    }

    [Fact]
    public void MarkAboveTheBooks_WithALaterAccountImported_IsConfirmedByMovingBothDates()
    {
        // The fund opens at 10,000,000, below its 12,000,000 mark. A further account of 3,000,000 is new capital, not a gain.
        var books = Books(new(2026, 1, 5), 10_000_000m);
        PostTo(books, new(2026, 1, 10), "Opening balances from Broker account 2", (LedgerAccounts.Cash, 3_000_000m, 0m), (LedgerAccounts.InvestorCapitalFor("lp-2"), 0m, 3_000_000m));
        DateOnly opened = new(2026, 1, 5), asOf = new(2026, 1, 31);

        var held = () => Opened(books, 12_000_000m, opened, asOf);

        held.Should().Throw<InvalidOperationException>().WithMessage("*new capital*'highWaterMarkDate' and 'openingBalanceDate' both as 20260105*");
        var confirmed = PerformanceFeeBasis.Measure(books, PerformanceFeeBasis.CurrentMark(books, Fund, 12_000_000m, opened, asOf, openingBalanceDate: opened), asOf, 0m);
        confirmed.CapitalMovementSinceMark.Should().Be(3_000_000m);
        Fee(confirmed).PerformanceFee.Should().Be(0m);
    }

    [Fact]
    public void FurtherAccountImported_AfterAFundAtItsMark_DoesNotHoldTheFee()
    {
        PostTo(_ledger, new(2026, 1, 10), "Opening balances from Broker account 2", (LedgerAccounts.Cash, 500_000m, 0m), (LedgerAccounts.InvestorCapitalFor("lp-1"), 0m, 500_000m));
        Post(new(2026, 1, 20), (LedgerAccounts.Cash, 100_000m, 0m), (LedgerAccounts.RealizedGain, 0m, 100_000m));

        Fee(Measure(new(2026, 1, 31))).PerformanceFee.Should().Be(20_000m);
    }

    [Fact]
    public void MarkOfZero_BeforeTheBooksOpen_ChargesAllPerformance()
    {
        var books = Books(new(2026, 1, 1), 10_000_000m);
        PostTo(books, new(2026, 1, 20), "Gain", (LedgerAccounts.Cash, 1_000_000m, 0m), (LedgerAccounts.RealizedGain, 0m, 1_000_000m));

        Fee(PerformanceFeeBasis.Measure(books, new(0m, MarkDate, null), new(2026, 1, 31), 0m)).PerformanceFee.Should().Be(200_000m);
    }

    [Theory]
    [InlineData(2025, 12, 30)]
    [InlineData(2026, 1, 31)]
    public void OpeningBalanceDate_OutsideTheMarkAndTheAccrual_IsRefused(int year, int month, int day)
    {
        var act = () => PerformanceFeeBasis.CurrentMark(_ledger, Fund, 10_000_000m, MarkDate, new(2026, 1, 31), openingBalanceDate: new DateOnly(year, month, day));

        act.Should().Throw<InvalidOperationException>().WithMessage("*opening balance date*");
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

    private PerformanceFeeBasisResult Settled(DateOnly asOf, DateOnly[] settled)
        => SettledFees(asOf, settled.Select(static date => new SettledCrystallization(date)).ToArray());

    private PerformanceFeeBasisResult SettledFees(DateOnly asOf, SettledCrystallization[] settled)
        => PerformanceFeeBasis.Measure(_ledger, PerformanceFeeBasis.CurrentMark(_ledger, Fund, 10_000_000m, MarkDate, asOf,
            settledCrystallizations: settled), asOf, 0m);

    private static PerformanceFeeBasisResult Opened(DomainLedger books, decimal highWaterMark, DateOnly opened, DateOnly asOf, decimal hurdleRate = 0m)
        => PerformanceFeeBasis.Measure(books, PerformanceFeeBasis.CurrentMark(books, Fund, highWaterMark, MarkDate, asOf, openingBalanceDate: opened),
            asOf, 0m, hurdleRate, 365);

    private static DomainLedger Books(DateOnly opened, decimal capital)
    {
        var books = new DomainLedger();
        PostTo(books, opened, "Contributed capital", (LedgerAccounts.Cash, capital, 0m), (LedgerAccounts.InvestorCapitalFor("lp-1"), 0m, capital));
        return books;
    }

    private static void PostTo(DomainLedger books, DateOnly date, string description, params (LedgerAccount account, decimal debit, decimal credit)[] lines)
        => books.PostLines(new DateTimeOffset(date.ToDateTime(new TimeOnly(12, 0)), TimeSpan.Zero), description, lines);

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
