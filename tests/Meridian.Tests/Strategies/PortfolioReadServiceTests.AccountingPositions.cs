using FluentAssertions;
using Meridian.Backtesting.Sdk;
using Meridian.Contracts.SecurityMaster;
using Meridian.Contracts.Workstation;
using Meridian.Strategies.Models;
using Meridian.Strategies.Services;
using NSubstitute;
using Xunit;

namespace Meridian.Tests.Strategies;

public sealed partial class PortfolioReadServiceTests
{
    [Fact]
    public void BuildSummary_AccountLots_PreservesAccountOrderSymbolOrderDirectionAndExactBasis()
    {
        var first = Lot(8, "abc");
        var second = Lot(2, "AbC");
        var shortLot = Lot(3, "XYZ") with { IsShort = true, Quantity = 0.25m, EntryPrice = 80m };
        var alpha = Account("alpha",
            [first, Lot(4, "XYZ"), Lot(5) with { IsShort = true }, shortLot, second],
            new Position("xyz", 0, 80m, 0m, 0m) { ExactQuantity = -0.25m },
            new Position("ABC", 20, 101.25m, 0m, 0m));
        var beta = Account("Beta", [Lot(6) with { EntryPrice = 65m }], new Position("ABC", 10, 65m, 0m, 0m));

        var summary = new PortfolioReadService().BuildSummary(AccountRun(beta, alpha))!;

        summary.HasRetainedAccountingPositionPopulation.Should().BeFalse();
        var rows = summary.AccountingPositions;
        rows.Select(r => (r.FinancialAccountId, r.Symbol)).Should().Equal(
            ("alpha", "ABC"), ("alpha", "xyz"), ("Beta", "ABC"));
        rows[0].Quantity.Should().Be(20m);
        rows[0].MonetaryBasis.Should().Be(2_025m);
        rows[0].QuantityUnit.Should().Be("Shares");
        rows[0].Multiplier.Should().Be(1m);
        rows[0].Currency.Should().Be("USD");
        rows[0].SecurityId.Should().Be(first.SecurityId);
        rows[0].IsShort.Should().BeFalse();
        rows[0].EvidenceReferences.Should().Equal(Reference(first), Reference(second));
        rows[1].IsShort.Should().BeTrue();
        rows[1].Quantity.Should().Be(-0.25m);
        rows[1].MonetaryBasis.Should().Be(20m);
        rows[1].EvidenceReferences.Should().Equal(Reference(shortLot));
        rows[2].MonetaryBasis.Should().Be(650m);
        rows.Should().OnlyContain(row => row.CoverageFailure == null);
    }

    [Fact]
    public void BuildSummary_DuplicateOccurrencesAndConflictingIds_KeepsBasisAndEvidenceWithoutPickingAnId()
    {
        var repeated = Lot(1);
        var other = Lot(2) with { SecurityId = Guid.Parse("00000000-0000-0000-0000-000000000002") };
        var account = Account("alpha", [repeated, other, repeated],
            new Position("ABC", 30, 101.25m, 0m, 0m), new Position("XYZ", 1, 10m, 0m, 0m));

        var row = new PortfolioReadService().BuildSummary(AccountRun(account))!.AccountingPositions.Single(row => row.Symbol == "ABC");

        row.SecurityId.Should().BeNull();
        row.MonetaryBasis.Should().Be(3_037.50m);
        row.EvidenceReferences.Should().Equal(Reference(repeated), Reference(other), Reference(repeated));
    }

    [Fact]
    public void BuildSummary_PositionLotsOverrideAccountLots_EvenWhenExplicitlyEmpty()
    {
        var own = Lot(5, "xyz") with { EntryPrice = 0m };
        var account = Account("alpha", [Lot(1), Lot(2, "XYZ")],
            new Position("ABC", 10, 101.25m, 0m, 0m, []),
            new Position("XYZ", 10, 0m, 0m, 0m, [Lot(3), own, Lot(4, "XYZ") with { IsShort = true }]));

        var rows = new PortfolioReadService().BuildSummary(AccountRun(account))!.AccountingPositions;

        rows[0].MonetaryBasis.Should().BeNull();
        rows[0].CoverageFailure.Should().NotBeNullOrEmpty();
        rows[0].EvidenceReferences.Should().BeEmpty();
        rows[1].MonetaryBasis.Should().Be(0m);
        rows[1].CoverageFailure.Should().BeNull();
        rows[1].EvidenceReferences.Should().Equal(Reference(own));
    }

    [Theory]
    [InlineData("currency")]
    [InlineData("missing-currency")]
    [InlineData("unit")]
    [InlineData("multiplier")]
    [InlineData("quantity")]
    public void BuildSummary_IncompleteAccountLots_RetainsEvidenceButWithholdsBasis(string discrepancy)
    {
        var first = Lot(1);
        var second = discrepancy switch
        {
            "currency" => Lot(2) with { FunctionalCurrency = "EUR" },
            "missing-currency" => Lot(2) with { FunctionalCurrency = null },
            "unit" => Lot(2) with { UnitKind = SecurityLotUnitKind.Units },
            "multiplier" => Lot(2) with { Multiplier = 100m },
            "quantity" => Lot(2) with { Quantity = 9.999m },
            _ => throw new ArgumentOutOfRangeException(nameof(discrepancy))
        };
        var account = Account("alpha", [first, second],
            new Position("ABC", 20, 101.25m, 0m, 0m), new Position("XYZ", 1, 10m, 0m, 0m));

        var row = new PortfolioReadService().BuildSummary(AccountRun(account))!.AccountingPositions.Single(row => row.Symbol == "ABC");

        row.MonetaryBasis.Should().BeNull();
        row.CoverageFailure.Should().NotBeNullOrEmpty();
        row.Quantity.Should().Be(20m);
        row.QuantityUnit.Should().Be(discrepancy == "unit" ? null : "Shares");
        row.Multiplier.Should().Be(discrepancy == "multiplier" ? null : 1m);
        row.EvidenceReferences.Should().Equal(Reference(first), Reference(second));
    }

    [Fact]
    public void BuildSummary_MixedLotSources_EnumeratesSharedLotsOnlyOnce()
    {
        IReadOnlyList<OpenLot> source = [Lot(1, "abc"), Lot(2, "DEF"), Lot(3, "XYZ")];
        var shared = Substitute.For<IReadOnlyList<OpenLot>>();
        shared.Count.Returns(source.Count);
        shared.GetEnumerator().Returns(_ => source.GetEnumerator());
        var account = Account("alpha", shared,
            new Position("ABC", 10, 101.25m, 0m, 0m),
            new Position("DEF", 10, 101.25m, 0m, 0m, []),
            new Position("MISSING", 10, 101.25m, 0m, 0m),
            new Position("XYZ", 10, 101.25m, 0m, 0m));

        var rows = new PortfolioReadService().BuildSummary(AccountRun(account))!.AccountingPositions;

        rows.Select(row => row.MonetaryBasis).Should().Equal(1_012.50m, null, null, 1_012.50m);
        shared.Received(1).GetEnumerator();
    }

    [Fact]
    public void BuildSummary_NoPositionNeedsAccountLots_DoesNotReadTheAccountCollection()
    {
        var unused = Substitute.For<IReadOnlyList<OpenLot>>();
        var account = Account("alpha", unused,
            new Position("ABC", 10, 101.25m, 0m, 0m, [Lot(1)]),
            new Position("XYZ", 10, 101.25m, 0m, 0m, []));

        var rows = new PortfolioReadService().BuildSummary(AccountRun(account))!.AccountingPositions;

        rows[0].MonetaryBasis.Should().Be(1_012.50m);
        rows[1].MonetaryBasis.Should().BeNull();
        unused.ReceivedCalls().Should().BeEmpty();
    }

    [Fact]
    public void BuildSummary_RetainedPopulation_UsesOnlyCopiedNativeEvidenceIncludingAnEmptyPopulation()
    {
        var unused = Substitute.For<IReadOnlyList<OpenLot>>();
        var entry = AccountRun(Account("alpha", unused, new Position("ABC", 10, 101.25m, 0m, 0m)));
        var result = entry.Metrics!;
        var snapshot = result.Snapshots.Single();
        var service = new PortfolioReadService();
        PortfolioSummary Read(IReadOnlyList<StrategyPositionAccountingEvidence> retained) =>
            service.BuildSummary(entry with
            {
                Metrics = result with { Snapshots = [snapshot with { AccountingPositions = retained }] }
            })!;
        string[] references = ["paper:acquisition", "paper:relief"];
        var native = new StrategyPositionAccountingEvidence("ABC", "alpha", null, false, 10m, 975m,
            "Shares", 1m, "USD", EvidenceReferences: references);

        var populated = Read([native]);
        var empty = Read([]);
        references[0] = "changed";

        populated.HasRetainedAccountingPositionPopulation.Should().BeTrue();
        var row = populated.AccountingPositions.Should().ContainSingle().Which;
        row.MonetaryBasis.Should().Be(975m);
        row.EvidenceReferences.Should().Equal("paper:acquisition", "paper:relief");
        empty.HasRetainedAccountingPositionPopulation.Should().BeTrue();
        empty.AccountingPositions.Should().BeEmpty();
        unused.ReceivedCalls().Should().BeEmpty();
    }

    [Fact]
    public async Task BuildSummary_CorrectedAccountLots_ConcurrentReadsKeepTheirOwnSnapshot()
    {
        var lot = Lot(1);
        var account = Account("alpha", [lot],
            new Position("ABC", 10, 101.25m, 0m, 0m), new Position("XYZ", 1, 10m, 0m, 0m));
        var original = AccountRun(account);
        var corrected = AccountRun(account with { OpenLots = [lot with { EntryPrice = 103m }] })
            with
        { RunId = original.RunId };
        var service = new PortfolioReadService();
        decimal? Read(StrategyRunEntry entry) => service.BuildSummary(entry)!.AccountingPositions.Single(row => row.Symbol == "ABC").MonetaryBasis;

        Read(original).Should().Be(1_012.50m);
        var bases = await Task.WhenAll(Task.Run(() => Read(corrected)), Task.Run(() => Read(original)))
            .WaitAsync(TimeSpan.FromSeconds(10));

        bases.Should().Equal(1_030m, 1_012.50m);
        Read(corrected).Should().Be(1_030m);
    }

    private static OpenLot Lot(int id, string symbol = "ABC") =>
        new(new Guid(id, 0, 0, new byte[8]), symbol, 10m, 101.25m,
            new DateTimeOffset(2026, 2, 10, 15, 0, 0, TimeSpan.Zero), new Guid(id, 1, 0, new byte[8]))
        {
            UnitKind = SecurityLotUnitKind.Shares,
            Multiplier = 1m,
            FunctionalCurrency = "USD",
            SecurityId = symbol.Equals("ABC", StringComparison.OrdinalIgnoreCase)
                ? Guid.Parse("00000000-0000-0000-0000-000000000001")
                : Guid.Parse("00000000-0000-0000-0000-000000000003")
        };

    private static string Reference(OpenLot lot) => $"simulation-lot:{lot.LotId:D}";

    private static FinancialAccountSnapshot Account(string id, IReadOnlyList<OpenLot> lots, params Position[] positions) =>
        new(id, id, FinancialAccountKind.Brokerage, null, 0m, 0m, 0m, 0m, 0m,
            positions.ToDictionary(p => p.Symbol, StringComparer.OrdinalIgnoreCase), new FinancialAccountRules(), lots)
        { FunctionalCurrency = "USD" };

    private static StrategyRunEntry AccountRun(params FinancialAccountSnapshot[] accounts)
    {
        var positions = accounts.SelectMany(a => a.Positions.Values).DistinctBy(p => p.Symbol)
            .ToDictionary(p => p.Symbol, StringComparer.OrdinalIgnoreCase);
        var entry = BuildEntryWithPositions(positions, 100_000m);
        var result = entry.Metrics!;
        var snapshot = result.Snapshots.Single() with { Accounts = accounts.ToDictionary(a => a.AccountId) };
        return entry with { Metrics = result with { Snapshots = [snapshot] } };
    }
}
