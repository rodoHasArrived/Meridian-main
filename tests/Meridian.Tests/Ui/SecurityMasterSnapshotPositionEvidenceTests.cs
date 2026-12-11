using FluentAssertions;
using Meridian.Backtesting.Sdk;
using Meridian.Contracts.SecurityMaster;
using Meridian.Ui.Shared.Services;

namespace Meridian.Tests.Ui;

public sealed class SecurityMasterSnapshotPositionEvidenceTests
{
    private static readonly Guid Selected = Guid.Parse("10000000-0000-0000-0000-000000000001");
    private static readonly Guid Other = Guid.Parse("10000000-0000-0000-0000-000000000002");
    private static readonly DateTimeOffset AsOf = new(2026, 1, 15, 0, 0, 0, TimeSpan.Zero);

    [Fact]
    public void MissingScopedPosition_DoesNotUseAggregateShortToPriceOrReverseAccountLot()
    {
        var lot = Lot(Selected);
        var aggregate = new Position("DUP", -1, 100m, 5m, 0m, [lot]);
        var snapshot = Snapshot(aggregate, [], [lot]);

        foreach (var accountId in new[] { "A", "unknown-account" })
        {
            var position = SecurityMasterSnapshotLotEconomics.ResolvePosition(snapshot, accountId, "DUP", Selected);
            var projected = SecurityMasterSnapshotLotEconomics.Project(lot, position);
            projected.IsShort.Should().BeFalse();
            projected.UnrealizedPnl.Should().BeNull();
        }

        SecurityMasterSnapshotLotEconomics.ResolvePosition(snapshot, null, "DUP", Selected).Should().BeSameAs(aggregate);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ConflictingRetainedIdentity_WithholdsSymbolLevelPosition(bool conflictInAccountLots)
    {
        var lot = Lot(Selected);
        var other = Lot(Other);
        var mark = new Position("DUP", 2, 100m, 16m, 0m, conflictInAccountLots ? [lot] : [lot, other]);
        var snapshot = Snapshot(mark, new() { ["DUP"] = mark }, conflictInAccountLots ? [lot, other] : [lot]);

        SecurityMasterSnapshotLotEconomics.ResolvePosition(snapshot, "A", "DUP", Selected).Should().BeNull();
    }

    private static OpenLot Lot(Guid securityId) => new(Guid.Empty, "DUP", 1m, 100m, AsOf, Guid.Empty)
    {
        SecurityId = securityId,
        UnitKind = SecurityLotUnitKind.Shares,
        Multiplier = 1m
    };

    private static PortfolioSnapshot Snapshot(Position aggregate, Dictionary<string, Position> positions, OpenLot[] lots)
    {
        var account = new FinancialAccountSnapshot("A", "Account A", FinancialAccountKind.Brokerage,
            null, 0m, 0m, 0m, 0m, 0m, positions, new(), lots);
        return new(AsOf, DateOnly.FromDateTime(AsOf.UtcDateTime), 0m, 0m, 0m, 0m, 0m, 0m,
            new Dictionary<string, Position> { ["DUP"] = aggregate },
            new Dictionary<string, FinancialAccountSnapshot> { ["A"] = account }, []);
    }
}
