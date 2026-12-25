using FluentAssertions;
using Meridian.Storage.Ledger;

namespace Meridian.Tests.Storage;

public sealed partial class AtomicTaxLotJournalStoreTests
{
    [LedgerDatabaseFact]
    [Trait("Category", "Integration")]
    public async Task LotStatesAsOf_ReturnTheBasisHeldOnEachDate_NotTheCurrentOne()
    {
        await using var fixture = await AmortFixture.CreateAsync(premium: true);
        var capitalReturn = await CapitalReturnCommandAsync(fixture);
        var returned = capitalReturn.CapitalReturn!.Projection.EconomicEvent!.EffectiveDate;
        await fixture.Store.AppendAssetPostingAsync(capitalReturn);
        var saleDate = new DateOnly(2026, 9, 1);
        await fixture.Store.AppendAssetPostingAsync((await fixture.CurrentBasisDisposalAsync(30m, saleDate, "states-as-of-sale")).Command);

        async Task<IReadOnlyList<(decimal Quantity, decimal Cost)>> StatesAsync(DateOnly date)
            => (await fixture.Restart().ListTaxLotStatesAsOfAsync(fixture.BookId, [fixture.Lot.TaxLotRecordId], date))
                .Select(static lot => (lot.OpenQuantity, lot.ToOpenLot().OpenFunctionalCostBasis)).ToArray();

        var original = fixture.Lot.ToOpenLot().OpenFunctionalCostBasis;
        (await StatesAsync(returned.AddDays(-1))).Should().Equal((fixture.Lot.OpenQuantity, original));
        (await StatesAsync(returned)).Should().Equal((fixture.Lot.OpenQuantity, original - 55m));
        (await StatesAsync(saleDate)).Should().ContainSingle().Which.Quantity.Should().Be(fixture.Lot.OpenQuantity - 30m);
        (await StatesAsync(fixture.Lot.AcquiredDate.AddDays(-1))).Should().BeEmpty();
        (await fixture.Store.ListTaxLotStatesAsOfAsync(Guid.NewGuid(), [fixture.Lot.TaxLotRecordId], saleDate))
            .Should().BeEmpty("a lot is read only through its own book");
    }
}
