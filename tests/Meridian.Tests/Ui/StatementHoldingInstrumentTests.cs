using System.Text.Json;
using FluentAssertions;
using Meridian.Contracts.FundStructure;
using Meridian.Contracts.Reconciliation;
using Meridian.FinancialOperations.Reconciliation.Connectors;
using Meridian.PortfolioRecords.FundAccounts;
using Meridian.Storage.FundAccounts;
using Meridian.Tests.Storage.FundAccounts;
using Xunit;

namespace Meridian.Tests.Ui;

/// <summary>Acceptance for options held in a statement. The account holds 1,000 in cash.</summary>
public sealed class StatementOptionHoldingTests : StatementHoldingHarness
{
    private const string Occ = "XYZ   270115C00150000";

    [Fact]
    public async Task LongAndShortOptions_AreValuedByContract_AndKeepTheirTerms()
    {
        var accounts = await OpenAsync();
        var service = Service(accounts);
        var run = await ImportFlexAsync("1420", Option(Occ, "2", "3.10", "620") + Option("XYZ   270115P00100000", "-1", "2", "-200"));

        var preview = (await service.PreviewAsync(run, _account, Importer))!;
        preview.Status.Should().Be(StatementHoldingPromotionStatus.Ready, string.Join(" ", preview.Refusals));
        preview.Cautions.Should().BeEmpty();
        (preview.Securities, preview.AccruedInterest, preview.Total).Should().Be((420m, null, 1_420m));
        await AcceptAsync(service, run, preview.ReviewToken!);

        (await accounts.GetCustodianSnapshotAsync(_account, End))!.Lines.OrderBy(line => line.Quantity)
            .Select(line => (line.Quantity, line.MarketValue, line.IsShort, line.AssetClass, line.ContractMultiplier))
            .Should().Equal((-1m, -200m, true, "Option", 100m), (2m, 620m, false, "Option", 100m));
        (await accounts.GetLatestBalanceSnapshotAsync(_account))!.SecuritiesMarketValue.Should().Be(420m);
    }

    // No account value is stated, so the contract arithmetic is the only check.
    [Theory]
    [InlineData(Occ, "100", "620", true, null)]
    [InlineData(Occ, "", "620", true, null)]
    [InlineData(Occ, "10", "62", true, null)]
    [InlineData(Occ, "", "6.20", false, "come to 620.00")]
    [InlineData(Occ, "10", "620", false, "come to 62.00")]
    [InlineData("XYZ1  270115C00150000", "", "620", true, "no contract size")]
    [InlineData("XYZ   260116C00150000", "100", "620", true, "expired on 2026-01-16")]
    public async Task ContractSize_DecidesTheValue(string symbol, string multiplier, string value, bool ready, string? message)
    {
        var accounts = await OpenAsync();
        var run = await ImportFlexAsync("0", Option(symbol, "2", "3.10", value, multiplier));

        var preview = (await Service(accounts).PreviewAsync(run, _account, Importer))!;

        preview.Status.Should().Be(ready ? StatementHoldingPromotionStatus.Ready : StatementHoldingPromotionStatus.Refused, string.Join(" ", preview.Refusals));
        if (message is not null)
            (ready ? preview.Cautions : preview.Refusals).Should().Contain(text => text.Contains(message));
    }

    [Fact]
    public async Task Future_IsRefused_EvenWhenThePartsAddUp()
    {
        var accounts = await OpenAsync();
        var run = await ImportFlexAsync("6000", Position("ESZ6", "FUT", "1", "100", "5000", "multiplier=\"50\""));
        (await Service(accounts).PreviewAsync(run, _account, Importer))!.Refusals.Should().ContainSingle(text => text.Contains("is a future"));
        await AssertUntouchedAsync(accounts);
    }

    private static string Option(string symbol, string quantity, string price, string value, string multiplier = "100")
        => Position(symbol, "OPT", quantity, price, value, multiplier.Length == 0 ? "" : $"multiplier=\"{multiplier}\"");
}

/// <summary>Acceptance for bonds held in a statement. The account holds 1,000 in cash.</summary>
public sealed class StatementBondHoldingTests : StatementHoldingHarness
{
    private const string Accrued = "accruedInt=\"125.50\"";

    [Theory]
    [InlineData("9950")] // The price is a percentage of face, and the value leaves the interest out.
    [InlineData("10075.50")] // The value includes the interest.
    public async Task AccruedInterest_IsCountedOnce_ApartFromTheValue(string value)
    {
        var accounts = await OpenAsync();
        var service = Service(accounts);
        var run = await ImportFlexAsync("11075.50", Bond("10000", "99.5", value, Accrued));

        var preview = (await service.PreviewAsync(run, _account, Importer))!;
        preview.Status.Should().Be(StatementHoldingPromotionStatus.Ready, string.Join(" ", preview.Refusals));
        (preview.Securities, preview.AccruedInterest, preview.Total, preview.Change).Should().Be((9_950m, 125.50m, 11_075.50m, 11_075.50m));
        await AcceptAsync(service, run, preview.ReviewToken!);

        var line = (await accounts.GetCustodianSnapshotAsync(_account, End))!.Lines.Should().ContainSingle().Which;
        (line.Identifier, line.IdentifierType, line.SecurityName, line.AssetClass).Should().Be(("037833100", "Cusip", "Synthetic note", "Bond"));
        (line.Quantity, line.MarketValue, line.AccruedInterest, line.Bond).Should().Be((10_000m, 9_950m, 125.50m, null));
        var balance = (await accounts.GetLatestBalanceSnapshotAsync(_account))!;
        (balance.SecuritiesMarketValue, balance.AccruedInterest).Should().Be((9_950m, 125.50m));
    }

    [Fact]
    public async Task StatedAccountValueWithoutTheInterest_IsFollowed()
    {
        var accounts = await OpenAsync();
        var run = await ImportFlexAsync("10950", Bond("10000", "99.5", "9950", Accrued));

        var preview = (await Service(accounts).PreviewAsync(run, _account, Importer))!;

        (preview.Status, preview.AccruedInterest, preview.Total).Should().Be((StatementHoldingPromotionStatus.Ready, null, 10_950m));
        preview.Cautions.Should().ContainSingle(text => text.Contains("does not add 125.50 USD"));
        preview.Positions.Should().OnlyContain(row => row.AccruedInterest == null);
    }

    // No account value is stated, so the quoting basis is the only check.
    [Theory]
    [InlineData("10000", "99.5", "4975", Accrued + " principalAdjustFactor=\"0.5\"", true, null)]
    [InlineData("-10000", "99.5", "-9950", "accruedInt=\"-125.50\"", true, null)]
    [InlineData("10000", "99.5", "9950", "", true, "no accrued interest")]
    [InlineData("10000", "99.5", "995000", Accrued, false, "99.5% of par comes to 9,950.00")]
    [InlineData("10000", "99.5", "9950", "accruedInt=\"-125.50\"", false, "contradict each other")]
    [InlineData("10000", "0", "9950", Accrued, false, "counted twice")]
    public async Task QuotingBasis_DecidesTheValue(string face, string price, string value, string terms, bool ready, string? message)
    {
        var accounts = await OpenAsync();
        var run = await ImportFlexAsync("0", Bond(face, price, value, terms));

        var preview = (await Service(accounts).PreviewAsync(run, _account, Importer))!;

        preview.Status.Should().Be(ready ? StatementHoldingPromotionStatus.Ready : StatementHoldingPromotionStatus.Refused, string.Join(" ", preview.Refusals));
        if (message is not null)
            (ready ? preview.Cautions : preview.Refusals).Should().Contain(text => text.Contains(message));
        if (!ready)
            await AssertUntouchedAsync(accounts);
    }

    [Fact]
    public void InstrumentTerms_NeverEnterRetainedEvidence()
        => JsonSerializer.Serialize(new StatementCanonicalRecord(StatementRecordKind.Position, External, "XYZ", 1m, 1m, 1m, "position", End)
        { Instrument = new("Bond", AccruedInterest: 1m) }).Should().NotContainEquivalentOf("instrument");

    internal static string Bond(string face, string price, string value, string terms)
        => Position("XYZ 4 1/8 11/15/32", "BOND", face, price, value, "cusip=\"037833100\" description=\"Synthetic note\" " + terms);
}

/// <summary>The same bond facts over the PostgreSQL account store.</summary>
[Trait("Category", "Integration")]
public sealed class StatementBondHoldingPostgresTests(FundAccountDatabaseFixture database)
    : StatementHoldingHarness, IClassFixture<FundAccountDatabaseFixture>
{
    [FundAccountDatabaseFact]
    public async Task PostgresAccounts_KeepAccruedInterestApart()
    {
        var accounts = new PostgresFundAccountService(new PostgresFundAccountStore(database.Options));
        await CreateAccountAsync(accounts, AccountTypeDto.Brokerage);
        var run = await ImportFlexAsync("11075.50", StatementBondHoldingTests.Bond("10000", "99.5", "9950", "accruedInt=\"125.50\""));
        var service = Service(accounts);
        await AcceptAsync(service, run, (await service.PreviewAsync(run, _account, Importer))!.ReviewToken!);

        var line = (await accounts.GetCustodianSnapshotAsync(_account, End))!.Lines.Should().ContainSingle().Which;
        (line.MarketValue, line.AccruedInterest, line.AssetClass).Should().Be((9_950m, 125.50m, "Bond"));
        (await accounts.GetLatestBalanceSnapshotAsync(_account))!.AccruedInterest.Should().Be(125.50m);
    }
}
