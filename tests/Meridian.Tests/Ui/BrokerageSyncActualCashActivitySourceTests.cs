using FluentAssertions;
using Meridian.Contracts.Workstation;
using Meridian.Strategies.Services;
using Meridian.Ui.Shared.Services;

namespace Meridian.Tests.Ui;

public sealed class BrokerageSyncActualCashActivitySourceTests
{
    private static readonly Guid FundAccountId = Guid.Parse("33333333-3333-3333-3333-333333333333");
    private static readonly Guid BondSecurityId = Guid.Parse("44444444-4444-4444-4444-444444444444");
    private static readonly DateOnly PeriodStart = new(2026, 6, 1);
    private static readonly DateOnly PeriodEnd = new(2026, 6, 30);

    [Fact]
    public async Task GetActualActivityAsync_ReturnsClassifiedCashForHeldSecuritiesInsideThePeriod()
    {
        var source = CreateSource(Projection(
            isStale: false,
            Cash("coupon-1", "Bond Interest Received", 125.50m, "2026-06-15", "ust10"),
            Cash("paydown-1", "PrincipalPaydown", 1_000m, "2026-06-20", "UST10"),
            Cash("dividend-1", "DIV", 12m, "2026-06-10", "UST10"),
            Cash("other-symbol", "Bond Interest Received", 9m, "2026-06-15", "MSFT"),
            Cash("cash-interest", "INT", 3m, "2026-06-15", null),
            Cash("alpaca-interest", "INT", 40m, "2026-06-16", "UST10"),
            Cash("late", "Bond Interest Received", 125.50m, "2026-07-15", "UST10")));

        var rows = await source.GetActualActivityAsync([Position()], PeriodStart, PeriodEnd);

        rows.Select(row => (row.ExternalTransactionId, row.Classification, row.IncomeAmount, row.PrincipalAmount, row.PayDate))
            .Should().Equal(
                ("coupon-1", "Income", 125.50m, 0m, new DateOnly(2026, 6, 15)),
                ("paydown-1", "Principal", 0m, 1_000m, new DateOnly(2026, 6, 20)),
                ("alpaca-interest", "Income", 40m, 0m, new DateOnly(2026, 6, 16)));
        rows.Should().OnlyContain(row =>
            row.SecurityId == BondSecurityId &&
            row.Symbol == "UST10" &&
            row.AccountId == FundAccountId.ToString("D") &&
            row.SourceName == BrokerageSyncActualCashActivitySource.SourceName);
    }

    [Fact]
    public async Task GetActualActivityAsync_KeepsTheBrokersSign_SoAReversalNetsAgainstItsReceipt()
    {
        var source = CreateSource(Projection(
            isStale: false,
            Cash("coupon-1", "Bond Interest Received", 125.50m, "2026-06-15", "UST10"),
            Cash("coupon-1-reversal", "Bond Interest Reversal", -125.50m, "2026-06-15", "UST10")));

        var rows = await source.GetActualActivityAsync([Position()], PeriodStart, PeriodEnd);

        rows.Select(row => row.IncomeAmount).Should().Equal(125.50m, -125.50m);
        rows.Sum(row => row.CashAmount).Should().Be(0m);
        rows.Should().OnlyContain(row => row.Classification == "Income" && row.PrincipalAmount == 0m);
    }

    [Fact]
    public async Task GetActualActivityAsync_ReturnsNothing_WhenProjectionIsStaleOrMissing()
    {
        var stale = CreateSource(Projection(isStale: true, Cash("coupon-1", "Bond Interest Received", 125.50m, "2026-06-15", "UST10")));
        var missing = new BrokerageSyncActualCashActivitySource((_, _) => Task.FromResult<FundAccountBrokerageSyncActivityDto?>(null));

        (await stale.GetActualActivityAsync([Position()], PeriodStart, PeriodEnd)).Should().BeEmpty();
        (await missing.GetActualActivityAsync([Position()], PeriodStart, PeriodEnd)).Should().BeEmpty();
    }

    [Fact]
    public async Task GetActualActivityAsync_PrefersRetainedHistory_EvenWhenProjectionIsStale()
    {
        // The latest projection no longer carries the coupon paid earlier in the period; the
        // retained history does.
        var projection = Projection(isStale: true);
        var source = new BrokerageSyncActualCashActivitySource(
            (_, _) => Task.FromResult<FundAccountBrokerageSyncActivityDto?>(projection),
            (_, _) => Task.FromResult<IReadOnlyList<FundAccountBrokerageCashTransactionDto>>(
                [Cash("coupon-1", "Bond Interest Received", 125.50m, "2026-06-15", "UST10")]));

        var rows = await source.GetActualActivityAsync([Position()], PeriodStart, PeriodEnd);

        rows.Should().ContainSingle(row => row.ExternalTransactionId == "coupon-1" && row.IncomeAmount == 125.50m);
    }

    [Fact]
    public async Task GetActualActivityAsync_SkipsAccountsThatAreNotLinkedFundAccounts()
    {
        var loads = 0;
        var source = new BrokerageSyncActualCashActivitySource((_, _) =>
        {
            loads++;
            return Task.FromResult<FundAccountBrokerageSyncActivityDto?>(null);
        });

        var rows = await source.GetActualActivityAsync(
            [new SecurityMasterAccountingPosition("UST10", BondSecurityId, "unscoped-account", 10_000m)],
            PeriodStart,
            PeriodEnd);

        rows.Should().BeEmpty();
        loads.Should().Be(0);
    }

    [Fact]
    public async Task GetActualActivityAsync_InclusiveWindowsRetainSharedTickerEvidenceWithoutGuessing()
    {
        var source = CreateSource(Projection(false,
            Cash("jan", "INT", 125m, "2026-01-31", "ust10"),
            Cash("feb", "INT", -125m, "2026-02-01", "UST10")));
        var position = Position();
        var other = position with { Symbol = " ust10 ", SecurityId = Guid.Parse("55555555-5555-5555-5555-555555555555") };
        var january = await source.GetActualActivityAsync([position, other],
            new DateOnly(2026, 1, 1), new DateOnly(2026, 1, 31));
        var february = await source.GetActualActivityAsync([position, position],
            new DateOnly(2026, 2, 1), new DateOnly(2026, 2, 28));

        january.Should().ContainSingle().Which.Should().Match<SecurityActualCashActivity>(row =>
            row.ExternalTransactionId == "jan" && row.SecurityId == null && row.Symbol == "UST10" && row.IncomeAmount == 125m);
        february.Should().ContainSingle().Which.Should().Match<SecurityActualCashActivity>(row =>
            row.ExternalTransactionId == "feb" && row.SecurityId == BondSecurityId && row.IncomeAmount == -125m);
    }

    [Fact]
    public async Task GetEvidenceAsync_FreshSnapshotAloneDoesNotProveHistoricalCoverage()
    {
        var missing = Guid.NewGuid().ToString("D");
        var evidence = await CreateSource(Projection(isStale: false)).GetEvidenceAsync(
            [Position(), Position() with { AccountId = "invalid" }, Position() with { AccountId = missing }],
            PeriodStart, PeriodEnd);

        evidence.Rows.Should().BeEmpty();
        evidence.UnavailableAccounts.Keys.Should().BeEquivalentTo(new[] { "invalid", missing, Position().AccountId });
    }

    [Theory]
    [InlineData("Covered", true, true)]
    [InlineData("Incomplete", true, false)]
    [InlineData("Covered", false, false)]
    public async Task GetEvidenceAsync_MissingCashRequiresSameLinkedSyncAndCoveredWindow(string coverage, bool sameSync, bool usable)
    {
        var projection = Projection(isStale: false);
        var source = new BrokerageSyncActualCashActivitySource((_, _) => Task.FromResult<FundAccountBrokerageSyncActivityDto?>(projection),
            loadWindow: (account, start, end, _) => Task.FromResult(new BrokerageCashFlowSummaryDto(account, projection.Link.ProviderId,
                projection.Link.ExternalAccountId, default, start, end, null, null, null, null, 1,
                [new("row", "Coupon", "Income", 125m, "EUR", new DateTimeOffset(2026, 6, 15, 12, 0, 0, TimeSpan.Zero), "UST10")],
                [], SyncedAt: sameSync ? projection.SyncedAt : projection.SyncedAt.AddMinutes(1))
            { LinkId = projection.Link.LinkId, Coverage = new(coverage, null, null, [], []) }));

        var evidence = await source.GetEvidenceAsync([Position()], PeriodStart, PeriodEnd);

        evidence.UnavailableAccounts.ContainsKey(Position().AccountId).Should().Be(!usable);
        if (sameSync)
            evidence.Rows.Should().ContainSingle(r => r.Currency == "EUR");
        else
            evidence.Rows.Should().BeEmpty();
    }

    [Theory]
    [InlineData("INT", "Other", false, "UST10", false)]
    [InlineData("INT", "Fee", false, "UST10", false)]
    [InlineData("TAX", "Withholding Tax", false, "UST10", false)]
    [InlineData("INT", "Interest", false, null, false)]
    [InlineData("INT", "Interest", false, "UST10", true)]
    [InlineData("INT", "Other", true, "UST10", true)]
    [InlineData("PrincipalPaydown", "Interest", false, "UST10", false)]
    [InlineData("PrincipalPaydown", "Other", true, "UST10", true)]
    [InlineData("unknown", "Interest", false, "UST10", false)]
    public async Task CoveredWindow_DoesNotReclassifyContradictoryTypedActivityFromRawCode(
        string code, string category, bool inferred, string? symbol, bool confirmed)
    {
        var projection = Projection(isStale: false);
        var source = new BrokerageSyncActualCashActivitySource((_, _) => Task.FromResult<FundAccountBrokerageSyncActivityDto?>(projection),
            loadWindow: (account, start, end, _) => Task.FromResult(new BrokerageCashFlowSummaryDto(account, projection.Link.ProviderId,
                projection.Link.ExternalAccountId, default, start, end, null, null, null, null, 1,
                [new BrokerageCashFlowEntryDto("row", code, category, 5000m, "USD", projection.SyncedAt, symbol)
                    { CategoryInferredFromText = inferred }],
                [], SyncedAt: projection.SyncedAt)
            { LinkId = projection.Link.LinkId, Coverage = new("Covered", null, null, [], []) }));

        var evidence = await source.GetEvidenceAsync([Position()], PeriodStart, PeriodEnd);
        evidence.Rows.Should().HaveCount(confirmed ? 1 : 0);
        evidence.UnavailableAccounts.ContainsKey(Position().AccountId).Should().Be(!confirmed);
    }

    [Fact]
    public async Task ProjectionWithTypedFeeCannotClearInterestFromRawCode()
    {
        var row = Cash("row", "INT", 5000m, "2026-06-15", "UST10") with { CanonicalCategory = "Fee" };
        var source = CreateSource(Projection(false, row));
        var evidence = await source.GetEvidenceAsync([Position()], PeriodStart, PeriodEnd);
        evidence.Rows.Should().BeEmpty();
        evidence.UnavailableAccounts[Position().AccountId].Should().Contain("conflicting");
    }

    [Fact]
    public async Task GetEvidenceAsync_StaleHistory_ReportsPositiveObservationsButNoNegativeEvidence()
    {
        var source = new BrokerageSyncActualCashActivitySource(
            (_, _) => Task.FromResult<FundAccountBrokerageSyncActivityDto?>(Projection(isStale: true)),
            (_, _) => Task.FromResult<IReadOnlyList<FundAccountBrokerageCashTransactionDto>>(
                [Cash("receipt", "Coupon", 125.50m, "2026-06-15", "UST10")]));

        var evidence = await source.GetEvidenceAsync([Position()], PeriodStart, PeriodEnd);

        evidence.Rows.Should().ContainSingle(r => r.ExternalTransactionId == "receipt");
        evidence.UnavailableAccounts[Position().AccountId].Should().Contain("stale");
    }

    [Theory]
    [InlineData("GBp", "GBX")]
    [InlineData("ZAr", "ZAr")]
    [InlineData(" gbp ", "GBP")]
    public async Task GetEvidenceAsync_KeepsTheStatedCurrencyUnit(string stated, string expected)
    {
        var evidence = await CreateSource(Projection(isStale: false,
            Cash("coupon", "INT", 250m, "2026-06-15", "UST10") with { Currency = stated })).GetEvidenceAsync([Position()], PeriodStart, PeriodEnd);

        evidence.Rows.Should().ContainSingle().Which.Currency.Should().Be(expected,
            "250 pence is not the GBP 250 coupon that was expected");
    }

    private static BrokerageSyncActualCashActivitySource CreateSource(FundAccountBrokerageSyncActivityDto projection) =>
        new((fundAccountId, _) => Task.FromResult(fundAccountId == FundAccountId ? projection : null));

    private static SecurityMasterAccountingPosition Position() =>
        new("UST10", BondSecurityId, FundAccountId.ToString("D"), 10_000m);

    private static FundAccountBrokerageCashTransactionDto Cash(string id, string type, decimal amount, string date, string? symbol) =>
        new(id, type, amount, "USD", DateTimeOffset.Parse($"{date}T12:00:00Z"), symbol);

    private static FundAccountBrokerageSyncActivityDto Projection(bool isStale, params FundAccountBrokerageCashTransactionDto[] cash)
    {
        var syncedAt = DateTimeOffset.Parse("2026-06-30T23:00:00Z");
        return new FundAccountBrokerageSyncActivityDto(
            FundAccountId,
            new WorkstationBrokerageAccountLinkDto(FundAccountId, "alpaca", "external-1", "Test account", syncedAt),
            new WorkstationBrokerageSyncStatusDto(
                FundAccountId, "alpaca", "external-1", default, IsLinked: true, IsStale: isStale,
                syncedAt, syncedAt, null, 1, 0, 0, cash.Length, 0, []),
            Balance: null,
            Positions: [],
            Orders: [],
            Fills: [],
            CashTransactions: cash,
            SyncedAt: syncedAt,
            RawSnapshotPath: "raw/snapshot.json",
            ProjectionPath: "projections/account.json");
    }
}
