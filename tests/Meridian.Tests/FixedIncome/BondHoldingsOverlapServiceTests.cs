using FluentAssertions;
using Meridian.Contracts.AssetOperations;
using Meridian.Contracts.FixedIncome;
using Meridian.Contracts.FundStructure;
using Meridian.Instruments.FixedIncome;
using NSubstitute;

namespace Meridian.Tests.FixedIncome;

public sealed class BondHoldingsOverlapServiceTests
{
    private static readonly DateOnly AsOf = new(2026, 1, 5);
    private static readonly DateTimeOffset KnownAt = new(2026, 1, 5, 18, 0, 0, TimeSpan.Zero);
    private readonly Guid _account = Guid.NewGuid();
    private readonly IBondReferenceService _reference = Substitute.For<IBondReferenceService>();
    private readonly List<CustodianPositionLineDto> _lines = [];

    [Fact]
    public async Task Compare_ShowsTheBondHeld_ItsIssuersOtherBonds_AndTheIssuersShareOfFaceInOneCurrency()
    {
        var candidate = Bond("Alpha 2028", " Alpha ");
        var sibling = Bond("Alpha 2030", "ALPHA");
        var other = Bond("Beta 2029", "Beta");
        var euro = Bond("Alpha 2031 EUR", "Alpha", "EUR");
        Hold(candidate, 60_000m);
        Hold(candidate, 40_000m);
        Hold(sibling, 50_000m, isShort: true);
        Hold(other, 50_000m);
        Hold(euro, 900_000m, currency: "EUR");

        var row = (await CompareAsync(0.75m, candidate)).Rows.Single();

        row.Held.Should().Be(new BondHeldPosition(candidate, "Alpha 2028", "USD", 100_000m));
        row.SameIssuer.Should().Equal(new BondHeldPosition(sibling, "Alpha 2030", "USD", -50_000m), new BondHeldPosition(euro, "Alpha 2031 EUR", "EUR", 900_000m));
        // (100,000 + 50,000 short) of 200,000 gross USD face; the euro bond is listed but not converted.
        row.IssuerShare.Should().Be(0.75m);
        row.ReachesIssuerLimit.Should().BeTrue();
        (await CompareAsync(0.76m, candidate)).Rows.Single().ReachesIssuerLimit.Should().BeFalse();
    }

    [Theory]
    [InlineData("issuer")]
    [InlineData("line")]
    public async Task Compare_WhenAHoldingCannotBeAttributed_LeavesTheShareUnknownRatherThanUnderstated(string gap)
    {
        var candidate = Bond("Alpha 2028", "Alpha");
        Hold(candidate, 10_000m);
        if (gap == "issuer")
            Hold(Bond("Mystery", null), 90_000m);
        else
            _lines.Add(Line("UNKNOWN-CUSIP", "USD", null, null, "Bond"));

        var result = await CompareAsync(0.05m, candidate);

        var row = result.Rows.Single();
        (row.IssuerShare, row.ReachesIssuerLimit, row.Held!.CurrentFace).Should().Be((null, false, 10_000m));
        row.IssuerShareReason.Should().NotBeNullOrWhiteSpace();
        if (gap == "line")
            result.Notes.Should().Contain(note => note.Contains("UNKNOWN-CUSIP"));
    }

    [Fact]
    public async Task Compare_IgnoresHoldingsRecordedAsAnotherAssetClass_AndReportsACleanZero()
    {
        var candidate = Bond("Alpha 2028", "Alpha");
        _lines.Add(Line("AAPL", "USD", Guid.NewGuid(), null, "Equity"));

        var row = (await CompareAsync(0.1m, candidate)).Rows.Single();

        (row.Held, row.IssuerShare, row.IssuerShareReason).Should().Be((null, 0m, null));
    }

    [Fact]
    public async Task Compare_WithoutAnAcceptedSnapshot_DoesNotSayTheAccountHoldsNothing()
    {
        var candidate = Bond("Alpha 2028", "Alpha");
        var source = Substitute.For<IAccountBondHoldingsSource>();

        var result = await new BondHoldingsOverlapService(_reference, source).CompareAsync(_account, new(AsOf, KnownAt, [candidate]));

        (result.HoldingsAsOf, result.Rows.Single().IssuerShare).Should().Be((null, null));
        result.Notes.Single().Should().Contain("does not mean the account holds none");
        await source.Received(1).GetHoldingsAsync(_account, AsOf, KnownAt, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Compare_SaysWhenHoldingsAreOlderThanTheScreen()
    {
        var candidate = Bond("Alpha 2028", "Alpha");
        Hold(candidate, 10_000m);
        (await CompareAsync(null, AsOf.AddDays(-3), candidate)).Notes[0].Should().Contain("2026-01-02");
    }

    private Task<BondHoldingsOverlapResult> CompareAsync(decimal? limit, params Guid[] ids) => CompareAsync(limit, AsOf, ids);

    private Task<BondHoldingsOverlapResult> CompareAsync(decimal? limit, DateOnly snapshotDate, params Guid[] ids)
    {
        var source = Substitute.For<IAccountBondHoldingsSource>();
        source.GetHoldingsAsync(_account, AsOf, KnownAt, Arg.Any<CancellationToken>())
            .Returns(new AccountBondHoldingsSnapshotDto(_account, snapshotDate, Guid.NewGuid(), new string('a', 64), "synthetic", [.. _lines]));
        return new BondHoldingsOverlapService(_reference, source).CompareAsync(_account, new(AsOf, KnownAt, ids, limit));
    }

    private Guid Bond(string name, string? issuer, string currency = "USD")
    {
        var id = Guid.NewGuid();
        _reference.GetReferenceAsOfAsync(id, AsOf, Arg.Any<CancellationToken>())
            .Returns(new BondReferenceDto(id, name, currency, issuer, null, name, null, null, 1));
        return id;
    }

    private void Hold(Guid id, decimal face, string currency = "USD", bool isShort = false)
        => _lines.Add(Line("held", currency, id, new(face, face, 1m, 1m, BondHoldingQuoteBasis.PercentOfCurrentFace, 100m, false, 0m,
            InvoiceBasis: BondHoldingInvoiceBasis.Nominal), "Bond", isShort));

    private CustodianPositionLineDto Line(string identifier, string currency, Guid? id, BondHoldingEconomicsDto? bond, string assetClass, bool isShort = false)
        => new(Guid.NewGuid(), Guid.NewGuid(), _account, AsOf, identifier, "SecurityId", 1m, 1m, currency, null, assetClass, isShort, SecurityId: id, Bond: bond);
}
