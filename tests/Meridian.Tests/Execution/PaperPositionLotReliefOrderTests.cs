using FluentAssertions;
using Meridian.Contracts.Api;
using Meridian.Contracts.SecurityMaster;
using Meridian.Execution.Services;
using Meridian.Ledger;

namespace Meridian.Tests.Execution;

/// <summary>Paper lots carrying durable ledger identities relieve in the ledger's own order.</summary>
[Trait("Category", "Unit")]
public sealed class PaperPositionLotReliefOrderTests
{
    private static readonly DateTimeOffset Day = new(2026, 2, 3, 14, 0, 0, TimeSpan.Zero);

    [Theory]
    [InlineData(PositionLotSelectionMethod.Fifo, LedgerTaxLotReliefMethod.Fifo)]
    [InlineData(PositionLotSelectionMethod.Lifo, LedgerTaxLotReliefMethod.Lifo)]
    [InlineData(PositionLotSelectionMethod.Hifo, LedgerTaxLotReliefMethod.Hifo)]
    public void CanonicalLots_OpenedTheSameDay_RelieveInLedgerOrder(
        PositionLotSelectionMethod method, LedgerTaxLotReliefMethod ledgerMethod)
    {
        // Same date and cost, with identities out of step with opening time.
        var lots = new[] { 2, 1, 3 }.Select((id, index) => (
            Id: new Guid(id, 0, 0, new byte[8]), OpenedAt: Day.AddHours(index))).ToArray();
        var position = new PaperPosition("MSFT") { UsesCanonicalLotOrdering = true };
        foreach (var lot in lots)
            position.RestoreLot(lot.Id.ToString("D"), 10m, 100m, 1_000m, lot.OpenedAt, lot.Id);
        var account = new LedgerAccount("Investments", LedgerAccountType.Asset);
        var ledger = LedgerTaxLotReliefProjector.Project(new LedgerTaxLotReliefInput(
            account, DateOnly.FromDateTime(Day.UtcDateTime).AddDays(1), 10m, 110m, ledgerMethod,
            lots.Select(lot => new LedgerTaxLot(
                lot.Id.ToString("D"), DateOnly.FromDateTime(lot.OpenedAt.UtcDateTime), 10m, 100m)
            {
                UnitKind = SecurityLotUnitKind.Shares,
                Multiplier = 1m,
            }).ToArray()));

        position.ConsumeLots(10m, method, isCoveringShort: false);

        var relieved = lots.Select(lot => lot.Id.ToString("D")).Except(position.GetLots().Select(lot => lot.LotId));
        relieved.Should().Equal(ledger.Selections.Select(selection => selection.Lot.LotId));
        relieved.Should().Equal(new Guid(1, 0, 0, new byte[8]).ToString("D"));
    }

    [Theory]
    [InlineData(PositionLotSelectionMethod.Fifo, 100)]
    [InlineData(PositionLotSelectionMethod.Lifo, 102)]
    public void SimulatedLots_OpenedTheSameDay_RelieveByOpeningTime(PositionLotSelectionMethod method, int expectedPrice)
    {
        var position = new PaperPosition("MSFT");
        for (var index = 0; index < 3; index++)
            position.AddLot(10m, 100m + index, Day.AddMinutes(index));

        position.ConsumeLots(10m, method, isCoveringShort: false);

        position.GetLots().Select(lot => lot.EntryPrice).Should().HaveCount(2).And.NotContain((decimal)expectedPrice);
    }

    [Fact]
    public void RescaleLots_KeepsDurableIdentityForLaterRelief()
    {
        var position = new PaperPosition("MSFT") { UsesCanonicalLotOrdering = true };
        position.RestoreLot("later", 10m, 100m, 1_000m, Day, new Guid(2, 0, 0, new byte[8]));
        position.RestoreLot("first", 10m, 100m, 1_000m, Day, new Guid(1, 0, 0, new byte[8]));

        position.RescaleLots(2m, 0.5m, 40m, 2_000m);
        position.ConsumeLots(20m, PositionLotSelectionMethod.Fifo, isCoveringShort: false);

        position.GetLots().Should().ContainSingle().Which.LotId.Should().Be("later");
    }
}
