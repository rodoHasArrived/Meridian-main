using FluentAssertions;
using Meridian.Ledger;
using Xunit;

namespace Meridian.Tests.Ledger;

/// <summary>
/// Capital liquidity ladder over synthetic capital activity. Expected balances are worked by hand:
/// settled USD 50,000 at the close of 14 Dec 2026; a 500,000 commitment with 100,000 called (due
/// 15 Jan) and 80,000 received; 110,000 of dealt redemption proceeds due 10 Jan; a 12,000
/// distribution payable 31 Dec; and a 200,000 subscription expected 5 Jan whose cash is unconfirmed.
/// </summary>
public sealed class FundCapitalLiquidityLadderTests
{
    private static readonly DateOnly AsOf = new(2026, 12, 14);
    private static readonly DateOnly Horizon = new(2027, 3, 31);

    private static FundCapitalLiquidityRequest Request() => new(
        "synthetic-fund",
        AsOf,
        Horizon,
        [new FundSettledCashBalance("USD", 50_000m, "synthetic-bank")],
        Commitments: [new FundCapitalCommitmentPosition("commit-a", "investor-a", "USD", 500_000m)],
        Calls: [new FundCapitalCallNotice("call-1", "commit-a", new(2027, 1, 15), 100_000m)],
        Receipts: [new FundCapitalCallReceipt("rcpt-1", "call-1", new(2026, 12, 10), 80_000m)],
        PendingSubscriptions: [new FundPendingSubscription("sub-1", "investor-b", "USD", new(2027, 1, 5), 200_000m)],
        Redemptions: [new FundRedemptionObligation("red-1", "investor-c", "USD", FundRedemptionObligationStatus.Dealt, new(2027, 1, 10), 110_000m)],
        Distributions: [new FundDistributionPayable("dist-1", "USD", new(2026, 12, 31), 12_000m)]);

    [Fact]
    public void Commitment_SeparatesUncalledCalledUnpaidAndUnfunded_AndNoneIsCash()
    {
        var usd = FundCapitalLiquidityLadderBuilder.Build(Request()).Currencies.Single();

        // 500,000 − 100,000 called = 400,000 uncalled; 100,000 − 80,000 = 20,000 owed; 500,000 − 80,000 = 420,000 unfunded.
        var line = usd.Commitments.Single();
        line.Called.Should().Be(100_000m);
        line.Funded.Should().Be(80_000m);
        line.Uncalled.Should().Be(400_000m);
        line.CalledUnpaid.Should().Be(20_000m);
        line.Unfunded.Should().Be(420_000m);
        line.OverdueCalledUnpaid.Should().Be(0m);

        usd.SettledCash.Should().Be(50_000m, "the 80,000 receipt is already in settled cash and is not added again");
        usd.Rows.Max(row => row.AnticipatedBalance).Should().BeLessThan(400_000m, "uncalled commitment is in no balance");
    }

    [Fact]
    public void Ladder_RunsEachTierFromSettledCash()
    {
        var usd = FundCapitalLiquidityLadderBuilder.Build(Request()).Currencies.Single();

        usd.Status.Should().Be(FundLiquidityLadderStatus.Complete);
        usd.Rows.Select(row => row.Date).Should().Equal(AsOf, new DateOnly(2026, 12, 31), new DateOnly(2027, 1, 5), new DateOnly(2027, 1, 10), new DateOnly(2027, 1, 15));
        // confirmed-only: 50,000 → 38,000 → 38,000 → −72,000 → −72,000 (nobody pays in)
        usd.Rows.Select(row => row.ConfirmedOnlyBalance).Should().Equal(50_000m, 38_000m, 38_000m, -72_000m, -72_000m);
        // contractual: adds the 20,000 still owed on the call when it falls due
        usd.Rows.Select(row => row.ContractualBalance).Should().Equal(50_000m, 38_000m, 38_000m, -72_000m, -52_000m);
        // anticipated: adds the unconfirmed 200,000 subscription
        usd.Rows.Select(row => row.AnticipatedBalance).Should().Equal(50_000m, 38_000m, 238_000m, 128_000m, 148_000m);

        usd.Gaps.Select(gap => (gap.Measure, gap.FirstShortfallDate, gap.Shortfall)).Should().Equal(
            ("confirmed-only", new DateOnly(2027, 1, 10), 72_000m),
            ("contractual", new DateOnly(2027, 1, 10), 72_000m));
        usd.Diagnostics.Should().Contain(item => item.Code == "fund.liquidity.shortfall" && item.Message.Contains("contingent capacity, not cash"));
    }

    [Fact]
    public void PendingSubscription_IsAnticipatedNotContractual()
    {
        var flow = FundCapitalLiquidityLadderBuilder.Build(Request()).Currencies.Single().Flows
            .Single(item => item.SourceId == "sub-1");

        flow.Certainty.Should().Be(FundLiquidityCertainty.Anticipated);
        flow.Amount.Should().Be(200_000m);
    }

    [Fact]
    public void OverdueCall_DowngradesToAnticipated_WhileOverduePayableStaysOwed()
    {
        var request = Request() with
        {
            Calls = [new FundCapitalCallNotice("call-1", "commit-a", new(2026, 12, 1), 100_000m)],
            Distributions = [new FundDistributionPayable("dist-1", "USD", new(2026, 12, 12), 12_000m)],
        };

        var usd = FundCapitalLiquidityLadderBuilder.Build(request).Currencies.Single();

        var call = usd.Flows.Single(item => item.SourceId == "call-1");
        call.Overdue.Should().BeTrue();
        call.LadderDate.Should().Be(AsOf);
        call.Certainty.Should().Be(FundLiquidityCertainty.Anticipated);
        usd.Commitments.Single().OverdueCalledUnpaid.Should().Be(20_000m);

        var distribution = usd.Flows.Single(item => item.SourceId == "dist-1");
        distribution.LadderDate.Should().Be(AsOf);
        distribution.Certainty.Should().Be(FundLiquidityCertainty.Contractual);

        // As-of row: 50,000 − 12,000 overdue payable; the overdue 20,000 receivable counts only as anticipated.
        var first = usd.Rows[0];
        first.ConfirmedOnlyBalance.Should().Be(38_000m);
        first.ContractualBalance.Should().Be(38_000m);
        first.AnticipatedBalance.Should().Be(58_000m);
        usd.Diagnostics.Should().Contain(item => item.Code == "fund.liquidity.call-overdue");
    }

    [Fact]
    public void MissingSettledCash_BlocksBalancesButListsFlows()
    {
        var blocked = FundCapitalLiquidityLadderBuilder.Build(Request() with
        {
            SettledCash = [new FundSettledCashBalance("USD", null, "bank-feed-stale")],
        }).Currencies.Single();

        blocked.Status.Should().Be(FundLiquidityLadderStatus.Blocked);
        blocked.SettledCash.Should().BeNull("an unavailable balance is not zero");
        blocked.Rows.Should().OnlyContain(row => row.ConfirmedOnlyBalance == null && row.ContractualBalance == null && row.AnticipatedBalance == null);
        blocked.Gaps.Should().BeEmpty();
        blocked.Flows.Should().HaveCount(4);
        blocked.Diagnostics.Select(item => item.Code).Should().Contain("fund.liquidity.settled-cash-unavailable");

        var absent = FundCapitalLiquidityLadderBuilder.Build(Request() with { SettledCash = [] }).Currencies.Single();
        absent.Status.Should().Be(FundLiquidityLadderStatus.Blocked);
        absent.Diagnostics.Select(item => item.Code).Should().Contain("fund.liquidity.settled-cash-missing");
    }

    [Fact]
    public void UnpricedRedemptionRequest_LeavesAnticipatedBalanceUnstated()
    {
        var usd = FundCapitalLiquidityLadderBuilder.Build(Request() with
        {
            Redemptions =
            [
                new FundRedemptionObligation("red-1", "investor-c", "USD", FundRedemptionObligationStatus.Dealt, new(2027, 1, 10), 110_000m),
                new FundRedemptionObligation("red-2", "investor-a", "USD", FundRedemptionObligationStatus.Requested, new(2027, 2, 15), null),
            ],
        }).Currencies.Single();

        usd.Status.Should().Be(FundLiquidityLadderStatus.Incomplete);
        usd.Rows.Should().OnlyContain(row => row.AnticipatedBalance == null);
        usd.Rows[^1].ContractualBalance.Should().Be(-52_000m, "the unknown request does not disturb contractual figures");
        usd.Diagnostics.Select(item => item.Code).Should().Contain("fund.liquidity.redemption-unpriced");
    }

    [Fact]
    public void Currencies_AreLadderedSeparatelyWithoutConversion()
    {
        var ladder = FundCapitalLiquidityLadderBuilder.Build(Request() with
        {
            SettledCash = [new FundSettledCashBalance("USD", 50_000m, "synthetic-bank"), new FundSettledCashBalance("EUR", 5_000m, "synthetic-bank")],
            Distributions =
            [
                new FundDistributionPayable("dist-1", "USD", new(2026, 12, 31), 12_000m),
                new FundDistributionPayable("dist-eur", "EUR", new(2026, 12, 31), 7_000m),
            ],
        });

        ladder.Currencies.Select(item => item.Currency).Should().Equal("EUR", "USD");
        var eur = ladder.Currencies[0];
        eur.Rows.Select(row => row.ContractualBalance).Should().Equal(5_000m, -2_000m);
        eur.Gaps.Should().ContainSingle(gap => gap.Measure == "contractual" && gap.Shortfall == 2_000m);
        ladder.Currencies[1].Rows[1].ContractualBalance.Should().Be(38_000m, "USD cash does not cover a EUR payable");
    }

    [Fact]
    public void FlowsAfterTheHorizon_AreListedButNotLaddered()
    {
        var usd = FundCapitalLiquidityLadderBuilder.Build(Request() with { HorizonEnd = new DateOnly(2027, 1, 7) }).Currencies.Single();

        usd.Rows.Select(row => row.Date).Should().Equal(AsOf, new DateOnly(2026, 12, 31), new DateOnly(2027, 1, 5));
        usd.Flows.Where(flow => !flow.WithinHorizon).Select(flow => flow.SourceId).Should().BeEquivalentTo("call-1", "red-1");
        usd.Gaps.Should().BeEmpty();
        usd.Diagnostics.Select(item => item.Code).Should().Contain("fund.liquidity.beyond-horizon");
    }

    [Fact]
    public void OverfundedCall_IsReportedNotNettedAgainstOtherCalls()
    {
        var usd = FundCapitalLiquidityLadderBuilder.Build(Request() with
        {
            Calls =
            [
                new FundCapitalCallNotice("call-1", "commit-a", new(2027, 1, 15), 100_000m),
                new FundCapitalCallNotice("call-2", "commit-a", new(2027, 2, 15), 50_000m),
            ],
            Receipts = [new FundCapitalCallReceipt("rcpt-1", "call-1", new(2026, 12, 10), 110_000m)],
        }).Currencies.Single();

        var line = usd.Commitments.Single();
        line.CalledUnpaid.Should().Be(50_000m, "the 10,000 excess on call-1 does not pay call-2");
        line.Funded.Should().Be(110_000m);
        // 500,000 − 150,000 uncalled + 50,000 owed = 400,000; the excess receipt does not shrink it.
        line.Unfunded.Should().Be(400_000m);
        usd.Diagnostics.Select(item => item.Code).Should().Contain("fund.liquidity.call-overfunded");
    }

    [Fact]
    public void ScheduledInvestmentSettlement_IsAContractualOutflow()
    {
        var usd = FundCapitalLiquidityLadderBuilder.Build(Request() with
        {
            OtherCashflows = [new FundScheduledCashflow("settle-1", "USD", new(2026, 12, 20), -30_000m, FundLiquidityCertainty.Contractual, "Investment-Settlement")],
        }).Currencies.Single();

        var row = usd.Rows.Single(item => item.Date == new DateOnly(2026, 12, 20));
        row.ContractualOutflows.Should().Be(30_000m);
        row.ConfirmedOnlyBalance.Should().Be(20_000m);
        usd.Flows.Single(item => item.SourceId == "settle-1").SourceKind.Should().Be("scheduled-investment-settlement");
    }

    [Fact]
    public void SameInputs_GiveTheSameDigest_AndAnyChangeMovesIt()
    {
        var first = FundCapitalLiquidityLadderBuilder.Build(Request());
        var again = FundCapitalLiquidityLadderBuilder.Build(Request());
        var changed = FundCapitalLiquidityLadderBuilder.Build(Request() with
        {
            SettledCash = [new FundSettledCashBalance("USD", 50_000.01m, "synthetic-bank")],
        });

        first.InputDigest.Should().HaveLength(64).And.Be(again.InputDigest);
        changed.InputDigest.Should().NotBe(first.InputDigest);
        first.Method.Should().Be("capital-activity-liquidity-ladder-v1");
    }

    [Fact]
    public void OverCalledCommitment_DoesNotNetAgainstAnotherInvestorsCapacity()
    {
        var usd = FundCapitalLiquidityLadderBuilder.Build(Request() with
        {
            Commitments =
            [
                new FundCapitalCommitmentPosition("commit-a", "investor-a", "USD", 100_000m),
                new FundCapitalCommitmentPosition("commit-b", "investor-b", "USD", 100_000m),
            ],
            Calls = [new FundCapitalCallNotice("call-1", "commit-a", new(2027, 1, 15), 150_000m)],
            Receipts = [],
        }).Currencies.Single();

        usd.Commitments.Single(line => line.CommitmentId == "commit-a").Uncalled.Should().Be(-50_000m);
        usd.Uncalled.Should().Be(100_000m, "only commit-b has capacity left; commit-a's over-call is reported, not netted");
        usd.Diagnostics.Select(item => item.Code).Should().Contain("fund.liquidity.commitment-overcalled");
    }

    [Fact]
    public void UnpricedRequestBeyondTheHorizon_DoesNotUnstateTheLadder()
    {
        var usd = FundCapitalLiquidityLadderBuilder.Build(Request() with
        {
            Redemptions = [new FundRedemptionObligation("red-2", "investor-a", "USD", FundRedemptionObligationStatus.Requested, new(2027, 6, 1), null)],
        }).Currencies.Single();

        usd.Status.Should().Be(FundLiquidityLadderStatus.Complete);
        usd.Rows.Should().OnlyContain(row => row.AnticipatedBalance != null);
        usd.Diagnostics.Select(item => item.Code).Should().NotContain("fund.liquidity.redemption-unpriced");
    }

    [Fact]
    public void CurrencyWithOnlyFundedCommitments_IsNotBlocked()
    {
        var ladder = FundCapitalLiquidityLadderBuilder.Build(Request() with
        {
            Commitments =
            [
                new FundCapitalCommitmentPosition("commit-a", "investor-a", "USD", 500_000m),
                new FundCapitalCommitmentPosition("commit-g", "investor-g", "GBP", 10_000m),
            ],
            Calls =
            [
                new FundCapitalCallNotice("call-1", "commit-a", new(2027, 1, 15), 100_000m),
                new FundCapitalCallNotice("call-g", "commit-g", new(2026, 11, 1), 10_000m),
            ],
            Receipts =
            [
                new FundCapitalCallReceipt("rcpt-1", "call-1", new(2026, 12, 10), 80_000m),
                new FundCapitalCallReceipt("rcpt-g", "call-g", new(2026, 11, 1), 10_000m),
            ],
        });

        var gbp = ladder.Currencies.Single(item => item.Currency == "GBP");
        gbp.Status.Should().Be(FundLiquidityLadderStatus.Complete);
        gbp.Rows.Should().BeEmpty();
        gbp.Diagnostics.Should().BeEmpty();
        gbp.Unfunded.Should().Be(0m);
    }

    [Fact]
    public void CallDueOnTheAsOfDate_AndUnpaidAtItsClose_IsAnticipated()
    {
        var usd = FundCapitalLiquidityLadderBuilder.Build(Request() with
        {
            Calls = [new FundCapitalCallNotice("call-1", "commit-a", AsOf, 100_000m)],
        }).Currencies.Single();

        var call = usd.Flows.Single(item => item.SourceId == "call-1");
        call.Overdue.Should().BeTrue("settled cash is the close of the as-of date and the receipt is not in it");
        call.Certainty.Should().Be(FundLiquidityCertainty.Anticipated);
    }

    [Fact]
    public void DuplicatedOrInconsistentActivity_IsRefused()
    {
        var duplicateReceipt = () => FundCapitalLiquidityLadderBuilder.Build(Request() with
        {
            Receipts = [new FundCapitalCallReceipt("rcpt-1", "call-1", new(2026, 12, 10), 40_000m), new FundCapitalCallReceipt("rcpt-1", "call-1", new(2026, 12, 10), 40_000m)],
        });
        duplicateReceipt.Should().Throw<ArgumentException>().WithMessage("*fund the call twice*");

        var futureReceipt = () => FundCapitalLiquidityLadderBuilder.Build(Request() with
        {
            Receipts = [new FundCapitalCallReceipt("rcpt-1", "call-1", new(2026, 12, 20), 80_000m)],
        });
        futureReceipt.Should().Throw<ArgumentException>().WithMessage("*after the as-of date*");

        var orphanCall = () => FundCapitalLiquidityLadderBuilder.Build(Request() with
        {
            Calls = [new FundCapitalCallNotice("call-1", "commit-missing", new(2027, 1, 15), 100_000m)],
        });
        orphanCall.Should().Throw<ArgumentException>().WithMessage("*was not supplied*");

        var dealtWithoutAmount = () => FundCapitalLiquidityLadderBuilder.Build(Request() with
        {
            Redemptions = [new FundRedemptionObligation("red-1", "investor-c", "USD", FundRedemptionObligationStatus.Dealt, new(2027, 1, 10), null)],
        });
        dealtWithoutAmount.Should().Throw<ArgumentException>().WithMessage("*struck proceeds*");

        var subCent = () => FundCapitalLiquidityLadderBuilder.Build(Request() with
        {
            Distributions = [new FundDistributionPayable("dist-1", "USD", new(2026, 12, 31), 12_000.001m)],
        });
        subCent.Should().Throw<ArgumentException>().WithMessage("*currency precision*");

        var confirmedOther = () => FundCapitalLiquidityLadderBuilder.Build(Request() with
        {
            OtherCashflows = [new FundScheduledCashflow("x", "USD", new(2027, 1, 1), 1m, FundLiquidityCertainty.Confirmed, "other")],
        });
        confirmedOther.Should().Throw<ArgumentException>().WithMessage("*contractual or anticipated*");
    }
}
