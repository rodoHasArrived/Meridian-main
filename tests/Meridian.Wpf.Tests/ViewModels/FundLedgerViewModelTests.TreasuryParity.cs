#if WINDOWS
using System.IO;
using System.Text.Json;
using FluentAssertions;
using Meridian.Contracts.FundStructure;
using Meridian.Contracts.Workstation;
using Meridian.PortfolioRecords.FundAccounts;
using Meridian.Reporting;
using Meridian.Strategies.Services;
using Meridian.Strategies.Storage;
using Meridian.Ui.Shared.Services;
using Meridian.Wpf.Services;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace Meridian.Wpf.Tests.ViewModels;

public sealed partial class FundLedgerViewModelTests
{
    [Theory]
    [InlineData("USD", 100, 0, 0)]
    [InlineData("EUR", 50, 12, 7)]
    public async Task TreasuryParity_SameScopeUsesRetainedObservationsAndCountsEachRunOnce(
        string currency, int reportedCash, int pendingSettlement, int reportedMargin)
    {
        const string profile = "alpha-fund";
        var date = new DateOnly(2026, 12, 3);
        var brokerReportedAt = new DateTimeOffset(2026, 12, 4, 15, 30, 0, TimeSpan.Zero);
        var syncedAt = brokerReportedAt.AddMinutes(2);
        var accounts = new InMemoryFundAccountService();
        var usd = await CreateAccountAsync(profile, "USD-BANK", "USD", AccountTypeDto.Bank);
        var eur = await CreateAccountAsync(profile, "EUR-BROKER", "EUR", AccountTypeDto.Brokerage);
        var unknown = await CreateAccountAsync(profile, "GBP-BROKER", "GBP", AccountTypeDto.Brokerage);
        var measuredZero = await CreateAccountAsync(profile, "CAD-BANK", "CAD", AccountTypeDto.Bank);
        var otherFund = await CreateAccountAsync("other-fund", "OTHER", "USD", AccountTypeDto.Bank);
        await accounts.RecordBalanceSnapshotAsync(new(usd.AccountId, date.AddDays(-2), "USD", 100m, "statement", PendingSettlement: 0m));
        await accounts.RecordBalanceSnapshotAsync(new(eur.AccountId, date, "EUR", 50m, "statement", PendingSettlement: 12m));
        await accounts.RecordBalanceSnapshotAsync(new(measuredZero.AccountId, date.AddDays(-1), "CAD", 0m, "statement", PendingSettlement: 0m));
        await accounts.RecordBalanceSnapshotAsync(new(otherFund.AccountId, date, "USD", 700m, "statement"));

        var runs = new StrategyRunStore();
        await runs.RecordRunAsync(BuildFundScopedRun("treasury-one"));
        await runs.RecordRunAsync(BuildFundScopedRun("treasury-two"));
        await runs.RecordRunAsync(BuildFundScopedRun("other-run") with { FundProfileId = "other-fund" });
        var portfolios = new PortfolioReadService();
        var security = new StubApplicationSecurityMasterQueryService();
        var temp = Directory.CreateTempSubdirectory("meridian-treasury-parity-");
        try
        {
            var projectionDirectory = temp.CreateSubdirectory(Path.Combine("projections", eur.AccountId.ToString("N")));
            var projectionPath = Path.Combine(projectionDirectory.FullName, "current.json");
            var link = new WorkstationBrokerageAccountLinkDto(eur.AccountId, "synthetic", "BROKER-EUR", eur.DisplayName, syncedAt.AddDays(-1));
            var status = new WorkstationBrokerageSyncStatusDto(eur.AccountId, link.ProviderId, link.ExternalAccountId,
                default, true, false, syncedAt, syncedAt, null, 0, 0, 0, 0, 0, []);
            var retained = new FundAccountBrokerageSyncActivityDto(
                eur.AccountId, link, status, null, [], [], [], [], syncedAt, string.Empty, projectionPath)
            {
                AccountState = BrokerReportedAccountState.NotReported(eur.AccountId, link, syncedAt) with
                {
                    Currency = "EUR",
                    ReportedAt = brokerReportedAt,
                    MarginDebit = 7m
                }
            };
            await File.WriteAllTextAsync(projectionPath, JsonSerializer.Serialize(retained, new JsonSerializerOptions(JsonSerializerDefaults.Web)));
            using var services = new ServiceCollection().BuildServiceProvider();
            var sync = new BrokeragePortfolioSyncService(
                new BrokeragePortfolioSyncOptions(temp.FullName, TimeSpan.FromMinutes(30), "synthetic"),
                [], [], [], services, NullLogger<BrokeragePortfolioSyncService>.Instance);
            var browser = new FundOperationsWorkspaceReadService(accounts, runs, portfolios,
                new NavAttributionService(security), new ReportGenerationService(security), brokerageSync: sync);
            var desktopAccounts = new FundAccountReadService(accounts);
            var desktop = new CashFinancingReadService(
                new StrategyRunWorkspaceService(runs, portfolios, new LedgerReadService()), desktopAccounts, sync);

            var query = new FundOperationsWorkspaceQuery(profile, Currency: currency, AsOf: brokerReportedAt.AddDays(-10));
            var workspace = await browser.GetWorkspaceAsync(query);
            var summary = await desktop.GetAsync(profile, currency);

            (await desktopAccounts.GetAccountsAsync(profile)).Should().Equal(workspace.Accounts);
            (await desktopAccounts.GetBankSnapshotsAsync(profile)).Should().Equal(workspace.BankSnapshots);
            workspace.Accounts.Select(row => row.AccountId).Should().BeEquivalentTo(
                new[] { usd.AccountId, eur.AccountId, unknown.AccountId, measuredZero.AccountId });
            workspace.RecordedRunCount.Should().Be(2);
            var browserSummary = workspace.CashFinancing;
            summary.Should().BeEquivalentTo(browserSummary, options => options
                .Excluding(value => value.Highlights)
                .Excluding(value => value.CashFlowEntryCount)
                .Excluding(value => value.ProjectedInflows)
                .Excluding(value => value.ProjectedOutflows)
                .Excluding(value => value.NetProjectedCashFlow)
                .Excluding(value => value.ProjectionBucketDays)
                .Excluding(value => value.CashFlowBuckets)
                .Excluding(value => value.CashFlowEntries));
            summary.TotalCash.Should().Be(reportedCash);
            summary.PendingSettlement.Should().Be(pendingSettlement);
            summary.MarginBalance.Should().Be(reportedMargin);
            summary.TotalEquity.Should().Be(2000m);

            var cash = summary.CashPositions!;
            cash.Should().HaveCount(4);
            cash.Single(row => row.Currency == "USD").Should().Be(
                new TreasuryCashPositionDto("USD", currency == "USD", 100m, 0m, 1, 0, 0, date.AddDays(-2), date.AddDays(-2)));
            cash.Single(row => row.Currency == "EUR").Should().Be(
                new TreasuryCashPositionDto("EUR", currency == "EUR", 50m, 12m, 1, 0, 0, date, date));
            cash.Single(row => row.Currency == "GBP").Should().Be(
                new TreasuryCashPositionDto("GBP", false, null, null, 1, 1, 0, null, null));
            cash.Single(row => row.Currency == "CAD").Should().Be(
                new TreasuryCashPositionDto("CAD", false, 0m, 0m, 1, 0, 0, date.AddDays(-1), date.AddDays(-1)));
            summary.MarginPositions.Should().BeEquivalentTo(new[]
            {
                new TreasuryMarginPositionDto("EUR", currency == "EUR", 7m, 1, 0, brokerReportedAt, brokerReportedAt),
                new TreasuryMarginPositionDto("GBP", false, null, 1, 1, null, null)
            });

            summary.CashFlowEntryCount.Should().Be(6);
            summary.ProjectionBucketDays.Should().Be(7);
            summary.CashFlowBuckets!.Sum(bucket => bucket.EventCount).Should().Be(6);
            browserSummary.CashFlowEntries.Should().BeNull();

            var noMarginReader = new CashFinancingReadService(
                new StrategyRunWorkspaceService(runs, portfolios, new LedgerReadService()), desktopAccounts);
            (await noMarginReader.GetAsync(profile, currency)).MarginPositions.Should().BeNull();

            using var canceled = new CancellationTokenSource();
            canceled.Cancel();
            Func<Task> loadCanceled = () => desktop.GetAsync(profile, currency, canceled.Token);
            await loadCanceled.Should().ThrowAsync<OperationCanceledException>();

            var selected = await browser.GetWorkspaceAsync(query with { SelectedLedgerIds = ["treasury-one"] });
            selected.RelatedRunIds.Should().Equal("treasury-one");
            selected.CashFinancing.TotalEquity.Should().Be(1000m);
            selected.CashFinancing.CashPositions.Should().BeEquivalentTo(summary.CashPositions);
            selected.CashFinancing.MarginPositions.Should().BeEquivalentTo(summary.MarginPositions);
        }
        finally
        {
            temp.Delete(recursive: true);
        }

        Task<AccountSummaryDto> CreateAccountAsync(string fund, string code, string ccy, AccountTypeDto type)
            => accounts.CreateAccountAsync(new(Guid.NewGuid(), type, code, code, ccy,
                brokerReportedAt.AddMonths(-1), "synthetic-test", FundId: ToFundId(fund)));
    }
}
#endif
