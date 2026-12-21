using System.Text.Json;
using FluentAssertions;
using Meridian.Contracts.AssetOperations;
using Meridian.Instruments.AssetOperations;
using Meridian.Storage.AssetOperations;

namespace Meridian.Tests.AssetOperations;

public sealed partial class AccountCashForecastTests
{
    private static AccountCashForecastRequestDto StressCase()
    {
        var bond = Guid.Parse("33333333-3333-4333-8333-333333333333");
        var coupon = Flow("coupon", "projection-1", AccountCashFlowStatus.Expected, 60000m)
            with
        { SecurityId = bond, CashReceiptDate = Start.AddDays(8) };
        var actual = Flow("wire", "receipt-1", AccountCashFlowStatus.Actual, 19000m) with { SecurityId = bond };
        var maturity = Flow("principal", "projection-2", AccountCashFlowStatus.Expected, 30000m)
            with
        { FlowType = "Maturity", CashReceiptDate = Start.AddDays(11) };
        var purchase = Flow("purchase", "projection-3", AccountCashFlowStatus.Expected, -125000m)
            with
        { FlowType = "UnsettledTrade", CashReceiptDate = Start.AddDays(11) };
        var input = Request([coupon, actual, maturity, purchase], 0m);
        return input with
        {
            CalculationVersion = AccountCashForecastEngine.NativeEngineVersion,
            ClosingCash = null,
            OpeningCash = input.OpeningCash! with { Amount = 100000m },
            PeriodEnd = Start.AddDays(14),
            BucketDays = 15,
            MinimumCashThreshold = 20000m,
            PaymentAllocations = [new("split", coupon.FlowId, actual.VersionId, 19000m, 20000m, 1000m,
                DeductionEvidence: Provenance("tax", AccountCashEvidenceRole.Observation, Start.AddDays(4)))]
        };
    }

    [Fact]
    public async Task ReceiptStress_JointDelayUncoversGapDespiteTwoSafeSingles_AndLeavesHistoryIntact()
    {
        var store = new FileAccountCashForecastStore(_dataRoot);
        await store.InitializeAsync();
        var service = new AccountCashForecastService(store);
        var snapshot = await service.CaptureAsync(StressCase());
        var before = JsonSerializer.Serialize(snapshot);
        var report = AccountCashForecastEngine.StressReceipts(snapshot);
        var usd = report.Currencies.Single();
        report.Scope.Should().Be(Scope);
        usd.Baseline.MinimumCash.Should().Be(64000m); // 100 + 19 + (60 - 20) + 30 - 125, thousands
        usd.Receipts.Should().HaveCount(2);
        usd.Receipts.Single(row => row.VersionId == "projection-1").Deferred.MinimumCash.Should().Be(24000m);
        usd.Receipts.Single(row => row.VersionId == "projection-2").Deferred.MinimumCash.Should().Be(34000m);
        usd.JointOnlyIncrease.Should().BeTrue();
        usd.Joint.FirstBreachDate.Should().Be(new DateOnly(2026, 10, 12));
        usd.WithheldAtJointMinimum.Should().Be(70000m);
        usd.BaselineAtJointMinimum.Should().Be(64000m);
        usd.Joint.MinimumCash.Should().Be(-6000m);
        usd.JointIncrease.Should().Be(26000m);
        var deferred = AccountCashForecastEngine.Preview(snapshot,
            usd.Receipts.Select(row => new AccountCashTimingDto(row.ExpectedFlowId, report.Through.AddDays(1))).ToArray());
        deferred.CurrencyLadders.Single().Liquidity.Should().Be(usd.Joint);
        JsonSerializer.Serialize(snapshot).Should().Be(before);
        var replay = (await service.GetHistoryAsync(Scope)).Single();
        JsonSerializer.Serialize(AccountCashForecastEngine.StressReceipts(replay)).Should().Be(JsonSerializer.Serialize(report));
    }

    [Fact]
    public void ReceiptStress_PastBreachCannotMaskNewDeficit()
    {
        var input = StressCase();
        var revised = input with
        {
            OpeningCash = input.OpeningCash! with { Amount = 0m },
            PaymentAllocations = [],
            Flows = [Flow("receipt", "bank", AccountCashFlowStatus.Actual, 100m) with { FlowType = "Transfer" },
                Flow("credit", "credit-v1", AccountCashFlowStatus.Expected, 10m) with { CashReceiptDate = Start.AddDays(8) },
                Flow("debit", "debit-v1", AccountCashFlowStatus.Expected, -90m) with { CashReceiptDate = Start.AddDays(8) }],
            MinimumCashThreshold = 20m
        };
        var snapshot = AccountCashForecastEngine.Build(revised);
        snapshot.CurrencyLadders!.Single().Liquidity!.FirstBreachDate.Should().Be(Start);
        var usd = AccountCashForecastEngine.StressReceipts(snapshot).Currencies.Single();
        usd.Baseline.FirstBreachDate.Should().BeNull();
        usd.Joint.FirstBreachDate.Should().Be(Start.AddDays(8));
        usd.JointIncrease.Should().Be(10m);
    }

    [Fact]
    public void ReceiptStress_SeparatesPriorGapAndRanksByIncrementalNeed()
    {
        var input = StressCase() with { MinimumCashThreshold = 70000m };
        var result = AccountCashForecastEngine.StressReceipts(AccountCashForecastEngine.Build(input)).Currencies.Single();
        result.Baseline.AdditionalFundingRequired.Should().Be(6000m);
        result.Joint.AdditionalFundingRequired.Should().Be(76000m);
        result.JointIncrease.Should().Be(70000m);
        result.Receipts.Select(row => row.Increase).Should().Equal(40000m, 30000m);
        result.JointOnlyIncrease.Should().BeFalse();
    }

    [Fact]
    public void ReceiptStress_RespectsRevisedDatesAndIgnoresOverdueCredits()
    {
        var input = StressCase();
        var revised = input with
        {
            ReceiptRevisions = [new("coupon", Start.AddDays(12), Provenance("notice", AccountCashEvidenceRole.Observation, Start.AddDays(6)))],
            Flows = [.. input.Flows, Flow("late", "past", AccountCashFlowStatus.Expected, 400000m)]
        };
        var snapshot = AccountCashForecastEngine.Build(revised);
        var usd = AccountCashForecastEngine.StressReceipts(snapshot).Currencies.Single();
        usd.Receipts.Should().HaveCount(2);
        usd.Receipts.Single(row => row.ExpectedFlowId == "coupon").ReceiptDate.Should().Be(Start.AddDays(12));
        usd.WithheldAtJointMinimum.Should().Be(30000m);
        usd.BaselineAtJointMinimum.Should().Be(24000m);
        snapshot.SnapshotId.Should().NotBe(AccountCashForecastEngine.Build(input).SnapshotId);
    }

    [Fact]
    public void ReceiptStress_NoFxPoolingAndCurrencyRoundingAtContributionBoundary()
    {
        var input = StressCase();
        var credit = Flow("yen", "JPY1", AccountCashFlowStatus.Expected, 100.5m)
            with
        { Currency = "JPY", CashReceiptDate = Start.AddDays(8) };
        var revised = input with
        {
            OpeningCash = null,
            NativeOpeningBalances = [input.OpeningCash!, input.OpeningCash! with { Currency = "JPY", Amount = 9007199254740993m,
                Provenance = Provenance("yen-open", AccountCashEvidenceRole.Observation, Start) }],
            Flows = [.. input.Flows, credit]
        };
        var results = AccountCashForecastEngine.StressReceipts(AccountCashForecastEngine.Build(revised)).Currencies;
        results.Single(row => row.Currency == "USD").JointIncrease.Should().Be(26000m);
        var yen = results.Single(row => row.Currency == "JPY");
        yen.Receipts.Single().Amount.Should().Be(101m);
        yen.Joint.MinimumCash.Should().Be(9007199254740993m);
        yen.Joint.MinimumAtOpening.Should().BeTrue();
        yen.WithheldAtJointMinimum.Should().Be(0m);
    }

    [Fact]
    public void ReceiptStress_RejectsMissingEvidenceForeignFlowsStalePeriodAndTampering()
    {
        var input = StressCase();
        foreach (var invalid in new[]
        {
            input with { OpeningCash = null },
            input with { OpeningCash = input.OpeningCash! with { Amount = 10000000000000000000000000000m } },
            input with { MinimumCashThreshold = 0.001m },
            input with { Flows = [.. input.Flows, Flow("other", "other", AccountCashFlowStatus.Actual, 5m) with { AccountId = "other" }] },
            input with { PeriodEnd = End },
            input with { PaymentAllocations = [] },
            input with { CalculationVersion = AccountCashForecastEngine.V3EngineVersion }
        })
        {
            var blocked = AccountCashForecastEngine.Build(invalid);
            FluentActions.Invoking(() => AccountCashForecastEngine.StressReceipts(blocked)).Should().Throw<ArgumentException>();
        }
        var baseline = AccountCashForecastEngine.Build(input);
        FluentActions.Invoking(() => AccountCashForecastEngine.StressReceipts(baseline with { SnapshotId = "forged" }))
            .Should().Throw<InvalidDataException>();
        FluentActions.Invoking(() => AccountCashForecastEngine.StressReceipts(baseline, new CancellationToken(true)))
            .Should().Throw<OperationCanceledException>();
    }
}
