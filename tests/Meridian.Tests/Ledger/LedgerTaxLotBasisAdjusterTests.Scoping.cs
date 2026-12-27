using FluentAssertions;
using Meridian.Contracts.SecurityMaster;
using Meridian.Ledger;
using Xunit;

namespace Meridian.Tests.Ledger;

public sealed partial class LedgerTaxLotBasisAdjusterTests
{
    [Fact]
    public void Apply_EqualSortKeysAcrossScopes_PreservesInputOrderThroughBasisFloors()
    {
        var lots = new[] { ScopedLot("lot-a", SecurityId, 5m, 50m), ScopedLot("lot-b", SecurityId, 5m, 50m), ScopedLot("lot-c", OtherSecurityId, 5m, 50m) };
        var date = new DateOnly(2026, 2, 1);
        LedgerTaxLotBasisAdjustment[] adjustments =
        [
            new(LedgerTaxLotBasisAdjustmentKind.Amortization, 2m, date, Reference: "same"),
            new(LedgerTaxLotBasisAdjustmentKind.Amortization, -20m, date, SecurityId, Reference: "SAME"),
            new(LedgerTaxLotBasisAdjustmentKind.Amortization, 3m, date, LotId: "lot-a", Reference: "Same"),
            new(LedgerTaxLotBasisAdjustmentKind.Amortization, -1m, date, Reference: "same"),
            new(LedgerTaxLotBasisAdjustmentKind.Amortization, 4m, date, LotId: "LOT-A", Reference: "SAME"),
            new(LedgerTaxLotBasisAdjustmentKind.Amortization, 5m, date, SecurityId, Reference: "Same")
        ];

        var result = LedgerTaxLotBasisAdjuster.Apply(lots, adjustments);

        // Lot A follows 5 -> 7 -> 0 -> 3 -> 2 -> 6 -> 11; regrouping scopes changes the result.
        result.Select(lot => lot.LotId).Should().Equal("lot-a", "lot-b", "lot-c");
        result.Select(lot => lot.UnitCost).Should().Equal(11m, 5m, 6m);
        result.Select(lot => lot.CostBasis).Should().Equal(110m, 50m, 60m);
        result.Select(lot => lot.Quantity).Should().Equal(10m, 10m, 10m);
        lots.Select(lot => lot.CostBasis).Should().Equal(50m, 50m, 50m);
    }

    [Fact]
    public void Apply_MixedScopes_SortsByDateThenKindThenReferenceBeforeApplying()
    {
        var lot = ScopedLot("lot-a", SecurityId, 3m, 30m);
        LedgerTaxLotBasisAdjustment[] adjustments =
        [
            new(LedgerTaxLotBasisAdjustmentKind.Amortization, 3m, new(2026, 3, 1)),
            new(LedgerTaxLotBasisAdjustmentKind.Amortization, 4m, new(2026, 2, 1), LotId: "lot-a", Reference: "z"),
            new(LedgerTaxLotBasisAdjustmentKind.Amortization, -10m, new(2026, 2, 1), SecurityId, Reference: "a"),
            new(LedgerTaxLotBasisAdjustmentKind.ReturnOfCapital, 5m, new(2026, 2, 1))
        ];

        var result = LedgerTaxLotBasisAdjuster.Apply([lot], adjustments);

        result.Single().UnitCost.Should().Be(7m, "the February capital return and negative amortization floor basis before the two increases");
        result.Single().CostBasis.Should().Be(70m);
        result.Single().Quantity.Should().Be(10m);
    }

    [Theory]
    [InlineData("LoT-A", true)]
    [InlineData(" lot-a ", false)]
    public void Apply_LotIdentity_IsCaseInsensitiveWithoutTrimmingAdjustmentScope(string adjustmentLotId, bool matches)
    {
        var lot = ScopedLot("lot-a", SecurityId);
        var adjustment = new LedgerTaxLotBasisAdjustment(LedgerTaxLotBasisAdjustmentKind.Amortization,
            1m, new(2026, 2, 1), LotId: adjustmentLotId);

        var result = LedgerTaxLotBasisAdjuster.Apply([lot], [adjustment]);

        result.Single().UnitCost.Should().Be(matches ? 11m : 10m);
        result.Single().CostBasis.Should().Be(matches ? 110m : 100m);
        if (!matches)
            result.Single().Should().BeSameAs(lot);
    }

    [Fact]
    public void Apply_CombinedScopes_DistinguishesUnscopedSecurityFromEmptySecurityIdentity()
    {
        var lots = new[]
        {
            ScopedLot("shared", SecurityId), ScopedLot("shared", OtherSecurityId),
            ScopedLot("shared", Guid.Empty), ScopedLot("shared", null), ScopedLot("different", SecurityId)
        };
        LedgerTaxLotBasisAdjustment[] adjustments =
        [
            new(LedgerTaxLotBasisAdjustmentKind.Amortization, 1m, new(2026, 2, 1)),
            new(LedgerTaxLotBasisAdjustmentKind.Amortization, 2m, new(2026, 2, 1), Guid.Empty, LotId: "  "),
            new(LedgerTaxLotBasisAdjustmentKind.Amortization, 3m, new(2026, 2, 1), LotId: "SHARED"),
            new(LedgerTaxLotBasisAdjustmentKind.Amortization, 5m, new(2026, 2, 1), SecurityId, LotId: "shared")
        ];

        var result = LedgerTaxLotBasisAdjuster.Apply(lots, adjustments);

        result.Select(lot => lot.SecurityId).Should().Equal(SecurityId, OtherSecurityId, Guid.Empty, null, SecurityId);
        result.Select(lot => lot.UnitCost).Should().Equal(19m, 14m, 16m, 14m, 11m);
        result.Select(lot => lot.CostBasis).Should().Equal(190m, 140m, 160m, 140m, 110m);
    }

    [Fact]
    public void Apply_ReusedCaseInsensitiveLotIds_EvaluatesEachSecurityAndAcquisitionIndependently()
    {
        var early = ScopedLot("Reused", SecurityId);
        var later = ScopedLot("reused", OtherSecurityId, exactBasis: null, acquiredDate: new(2026, 2, 1));
        LedgerTaxLotBasisAdjustment[] adjustments =
        [
            new(LedgerTaxLotBasisAdjustmentKind.Amortization, 1m, new(2026, 1, 15), LotId: "REUSED"),
            new(LedgerTaxLotBasisAdjustmentKind.Amortization, 2m, new(2026, 2, 15), OtherSecurityId, LotId: "reused"),
            new(LedgerTaxLotBasisAdjustmentKind.Amortization, 4m, new(2026, 3, 15), SecurityId, LotId: "Reused")
        ];

        var forward = LedgerTaxLotBasisAdjuster.Apply([early, later], adjustments);
        var reverse = LedgerTaxLotBasisAdjuster.Apply([later, early], adjustments);

        forward.Select(lot => lot.UnitCost).Should().Equal(15m, 12m);
        reverse.Select(lot => lot.UnitCost).Should().Equal(12m, 15m);
        forward[0].CostBasis.Should().Be(150m);
        forward[1].CostBasis.Should().BeNull("unknown authoritative basis remains distinct from zero");
        reverse[0].CostBasis.Should().BeNull();
        reverse[1].CostBasis.Should().Be(150m);
    }

    [Fact]
    public void Apply_AllScopedCandidatesRejected_PreservesOriginalInstanceAndPrecision()
    {
        var lot = new LedgerTaxLot("current", new(2026, 2, 1), 2.000000000001m, 0.001234567890123m,
            SecurityId, costBasis: 0.002469135780247234567890123m)
        {
            UnitKind = SecurityLotUnitKind.Shares,
            Multiplier = 1m
        };
        LedgerTaxLotBasisAdjustment[] adjustments =
        [
            new(LedgerTaxLotBasisAdjustmentKind.Split, 2m, new(2026, 2, 1)),
            new(LedgerTaxLotBasisAdjustmentKind.Factor, 0.5m, new(2026, 1, 31), SecurityId),
            new(LedgerTaxLotBasisAdjustmentKind.Amortization, 1m, new(2026, 3, 1), OtherSecurityId, "CURRENT"),
            new(LedgerTaxLotBasisAdjustmentKind.Amortization, 100m, new(2026, 3, 1), SecurityId, "elsewhere"),
            new((LedgerTaxLotBasisAdjustmentKind)999, 1m, new(2026, 3, 1), OtherSecurityId, "current")
        ];

        var result = LedgerTaxLotBasisAdjuster.Apply([lot], adjustments);

        result.Should().ContainSingle().Which.Should().BeSameAs(lot);
        result[0].Quantity.Should().Be(2.000000000001m);
        result[0].UnitCost.Should().Be(0.001234567890123m);
        result[0].CostBasis.Should().Be(0.002469135780247234567890123m);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Apply_InvalidUnmatchedAdjustment_ValidatesEvenWithoutOpenLots(bool empty)
    {
        IReadOnlyList<LedgerTaxLot> lots = empty ? [] : [ScopedLot("held", SecurityId)];
        var invalid = new LedgerTaxLotBasisAdjustment(LedgerTaxLotBasisAdjustmentKind.Factor,
            0m, new(2026, 2, 1), OtherSecurityId, "absent");

        var act = () => LedgerTaxLotBasisAdjuster.Apply(lots, [invalid]);

        act.Should().Throw<ArgumentOutOfRangeException>().WithParameterName("Value");
    }

    [Fact]
    public void Apply_InvalidWashSaleTarget_ValidatesEvenWithoutOpenLots()
    {
        var invalid = new LedgerTaxLotBasisAdjustment(LedgerTaxLotBasisAdjustmentKind.WashSale,
            1m, new(2026, 2, 1), OtherSecurityId, " \t");

        var act = () => LedgerTaxLotBasisAdjuster.Apply([], [invalid]);

        act.Should().Throw<ArgumentException>().WithParameterName("LotId");
    }

    [Fact]
    public void Apply_DuplicateAdjustmentInstances_PreservesEverySuppliedOccurrence()
    {
        var lot = ScopedLot("lot-a", SecurityId);
        var adjustment = new LedgerTaxLotBasisAdjustment(LedgerTaxLotBasisAdjustmentKind.Amortization,
            1m, new(2026, 2, 1), SecurityId, "lot-a", "same-evidence");

        var result = LedgerTaxLotBasisAdjuster.Apply([lot], [adjustment, adjustment]);

        result.Single().UnitCost.Should().Be(12m);
        result.Single().CostBasis.Should().Be(120m);
        lot.CostBasis.Should().Be(100m);
    }

    [Fact]
    public void Apply_ForwardAcquiredWashSaleReplacement_KeepsEarliestApplicableCarryDate()
    {
        var lot = new LedgerTaxLot("replacement", new(2026, 5, 20), 10m, 10m, SecurityId,
            holdingPeriodStartDate: new(2026, 4, 1), costBasis: 100m)
        {
            UnitKind = SecurityLotUnitKind.Shares,
            Multiplier = 1m
        };
        LedgerTaxLotBasisAdjustment[] adjustments =
        [
            new(LedgerTaxLotBasisAdjustmentKind.WashSale, 7m, new(2026, 5, 10), SecurityId, "replacement", HoldingPeriodCarryDate: new(2024, 1, 1)),
            new(LedgerTaxLotBasisAdjustmentKind.WashSale, 3m, new(2026, 5, 1), SecurityId, "REPLACEMENT", HoldingPeriodCarryDate: new(2025, 1, 1)),
            new(LedgerTaxLotBasisAdjustmentKind.WashSale, 0m, new(2026, 5, 15), SecurityId, "replacement", HoldingPeriodCarryDate: new(2026, 5, 1)),
            new(LedgerTaxLotBasisAdjustmentKind.WashSale, 1000m, new(2026, 5, 12), OtherSecurityId, "replacement", HoldingPeriodCarryDate: new(2020, 1, 1))
        ];

        var result = LedgerTaxLotBasisAdjuster.Apply([lot], adjustments);

        result.Single().UnitCost.Should().Be(11m);
        result.Single().CostBasis.Should().Be(110m);
        result.Single().HoldingPeriodStartDate.Should().Be(new DateOnly(2024, 1, 1));
        result.Single().AcquiredDate.Should().Be(new DateOnly(2026, 5, 20));
        lot.HoldingPeriodStartDate.Should().Be(new DateOnly(2026, 4, 1));
    }

    [Fact]
    public async Task Apply_ConcurrentInvocationsWithReusedLotIds_KeepScopeAndInputStateIsolated()
    {
        var lots = new[] { ScopedLot("shared", SecurityId), ScopedLot("SHARED", OtherSecurityId) };
        var first = new LedgerTaxLotBasisAdjustment(LedgerTaxLotBasisAdjustmentKind.Amortization,
            2m, new(2026, 2, 1), SecurityId, "shared");
        var second = new LedgerTaxLotBasisAdjustment(LedgerTaxLotBasisAdjustmentKind.ReturnOfCapital,
            3m, new(2026, 2, 1), OtherSecurityId, "shared");
        var start = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var workers = Enumerable.Range(0, 8).Select(worker => Task.Run(async () =>
        {
            await start.Task;
            for (var repetition = 0; repetition < 25; repetition++)
            {
                var firstScope = worker % 2 == 0;
                var result = LedgerTaxLotBasisAdjuster.Apply(lots, [firstScope ? first : second]);
                result[0].CostBasis.Should().Be(firstScope ? 120m : 100m);
                result[1].CostBasis.Should().Be(firstScope ? 100m : 70m);
                result[0].UnitCost.Should().Be(firstScope ? 12m : 10m);
                result[1].UnitCost.Should().Be(firstScope ? 10m : 7m);
                result[firstScope ? 1 : 0].Should().BeSameAs(lots[firstScope ? 1 : 0]);
            }
        })).ToArray();

        start.SetResult(true);
        await Task.WhenAll(workers).WaitAsync(TimeSpan.FromSeconds(30));

        lots.Select(lot => lot.CostBasis).Should().Equal(100m, 100m);
        lots.Select(lot => lot.UnitCost).Should().Equal(10m, 10m);
    }

    [Fact]
    public void Apply_NullLot_ValidatesOnlyAfterTheNonemptyAdjustmentList()
    {
        LedgerTaxLot[] lots = [null!];
        var unrelated = new LedgerTaxLotBasisAdjustment(LedgerTaxLotBasisAdjustmentKind.Amortization,
            1m, new(2026, 2, 1), LotId: "another-lot");
        var invalid = new LedgerTaxLotBasisAdjustment(LedgerTaxLotBasisAdjustmentKind.Factor,
            0m, new(2026, 2, 1));

        LedgerTaxLotBasisAdjuster.Apply(lots, []).Should().BeSameAs(lots);
        Action applyUnrelated = () => LedgerTaxLotBasisAdjuster.Apply(lots, [unrelated]);
        Action applyInvalid = () => LedgerTaxLotBasisAdjuster.Apply(lots, [unrelated, invalid]);

        applyUnrelated.Should().Throw<ArgumentNullException>().WithParameterName("lot");
        applyInvalid.Should().Throw<ArgumentOutOfRangeException>().WithParameterName("Value");
    }

    [Fact]
    public void Apply_ApplicableUndefinedKind_PreservesTheUnsupportedTransformError()
    {
        var lot = ScopedLot("selected", SecurityId);
        var adjustment = new LedgerTaxLotBasisAdjustment((LedgerTaxLotBasisAdjustmentKind)999,
            1m, new(2026, 2, 1), SecurityId, "SELECTED");

        Action act = () => LedgerTaxLotBasisAdjuster.Apply([lot], [adjustment]);

        act.Should().Throw<ArgumentOutOfRangeException>().WithParameterName("adjustment");
        lot.CostBasis.Should().Be(100m);
    }

    [Fact]
    public void Project_ScopedAdjustmentAndFullLotDisposal_PreserveExactBalancedJournalAmounts()
    {
        const string financialAccountId = "synthetic-broker";
        var account = LedgerAccounts.Securities(LedgerSecurityKey.Unresolved("SCOPE"), financialAccountId);
        var selected = ScopedLot("selected", SecurityId, exactBasis: 100.0001m);
        var ignored = ScopedLot("ignored", OtherSecurityId, 30m, 300m);
        LedgerTaxLotBasisAdjustment[] adjustments =
        [
            new(LedgerTaxLotBasisAdjustmentKind.Amortization, 0.01m, new(2026, 2, 1), SecurityId, "SELECTED"),
            new(LedgerTaxLotBasisAdjustmentKind.Amortization, 1000m, new(2026, 2, 1), OtherSecurityId, "selected")
        ];
        var input = new LedgerTaxLotReliefInput(account, new(2026, 3, 1), quantitySold: 10m, salePrice: 15m,
            LedgerTaxLotReliefMethod.SpecificId, [selected, ignored], financialAccountId,
            specificLotIds: [selected.LotId], basisAdjustments: adjustments);

        var projection = LedgerTaxLotReliefProjector.Project(input);
        var journal = projection.ToJournalEntry(Guid.Parse("00000000-0000-0000-0000-000000000101"),
            new DateTimeOffset(2026, 3, 1, 12, 0, 0, TimeSpan.Zero), "Synthetic scoped disposal");

        projection.Proceeds.Should().Be(150m);
        projection.CostBasis.Should().Be(100.1001m);
        projection.RealizedGainOrLoss.Should().Be(49.8999m);
        projection.EffectiveLots[1].Should().BeSameAs(ignored);
        projection.AppliedAdjustments.Should().Equal(adjustments);
        journal.Lines.Select(line => (line.Account, line.Debit, line.Credit)).Should().Equal(
            (LedgerAccounts.CashFor(financialAccountId), 150m, 0m),
            (account, 0m, 100.1001m),
            (LedgerAccounts.RealizedGainOrDefault(financialAccountId), 0m, 49.8999m));
        projection.TotalDebits.Should().Be(150m);
        projection.TotalCredits.Should().Be(150m);
        journal.IsBalanced.Should().BeTrue();
    }

    private static LedgerTaxLot ScopedLot(string lotId, Guid? securityId, decimal unitCost = 10m,
        decimal? exactBasis = 100m, DateOnly? acquiredDate = null) =>
        new(lotId, acquiredDate ?? new DateOnly(2026, 1, 1), 10m, unitCost, securityId, costBasis: exactBasis)
        {
            UnitKind = SecurityLotUnitKind.Shares,
            Multiplier = 1m
        };
}
