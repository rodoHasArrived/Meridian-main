using FluentAssertions;
using Meridian.Application.SecurityMaster;
using Meridian.Contracts.FundStructure;
using Meridian.Contracts.Workstation;
using Meridian.PortfolioRecords.FundAccounts;
using Meridian.Reporting;
using Meridian.Strategies.Services;
using Meridian.Strategies.Storage;
using Meridian.Ui.Shared.Services;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace Meridian.Tests.Ui;

/// <summary>
/// What a fund's and the company's money totals add when broker links overlap or change: one broker
/// account linked in two funds, and a balance that still belongs to the link before a relink.
/// </summary>
public sealed class LinkedAccountMoneyTests : IDisposable
{
    private const string FundX = "fund-x";
    private const string FundY = "fund-y";
    private static readonly DateOnly Day = new(2026, 12, 23);
    private readonly string _root = Path.Combine(Path.GetTempPath(), "meridian-linked-money-tests", Guid.NewGuid().ToString("N"));
    private readonly InMemoryFundAccountService _accounts = new();
    private readonly ServiceProvider _services;
    private readonly BrokeragePortfolioSyncService _sync;
    private readonly FundOperationsWorkspaceReadService _workspace;

    public LinkedAccountMoneyTests()
    {
        Directory.CreateDirectory(_root);
        _services = new ServiceCollection().AddSingleton<IFundAccountService>(_accounts).BuildServiceProvider();
        _sync = new BrokeragePortfolioSyncService(new BrokeragePortfolioSyncOptions(_root, TimeSpan.FromMinutes(30), "alpaca"),
            catalogs: [], portfolioAdapters: [], activityAdapters: [], services: _services,
            logger: NullLogger<BrokeragePortfolioSyncService>.Instance);
        var securityMaster = new NullSecurityMasterQueryService();
        _workspace = new FundOperationsWorkspaceReadService(_accounts, new StrategyRunStore(), new PortfolioReadService(),
            new NavAttributionService(securityMaster), new ReportGenerationService(securityMaster), brokerageSync: _sync);
    }

    [Fact]
    public async Task OneBrokerAccountInTwoFunds_StaysInEachFundRowAndOnceInTheCompanyRow()
    {
        var x = await CreateAsync(FundX, "X-IB", AccountTypeDto.Brokerage, "aaaaaaaa-0000-0000-0000-000000000001");
        var y = await CreateAsync(FundY, "Y-IB", AccountTypeDto.Brokerage, "bbbbbbbb-0000-0000-0000-000000000001");
        foreach (var account in new[] { x, y })
            await RecordAsync(account, await LinkAsync(account, "U-1", "live"), 500_000m);

        var workspace = await ReadAsync(FundX);

        var rows = workspace.Reporting.CrossFundConsolidations!;
        var company = rows.Single(static row => row.Scope == CrossFundReportingConsolidationScopeDto.Company);
        var fundX = rows.Single(static row => row.Scope == CrossFundReportingConsolidationScopeDto.Fund && row.Label == FundX);
        var fundY = rows.Single(static row => row.Scope == CrossFundReportingConsolidationScopeDto.Fund && row.Label != FundX);
        company.TotalCash.Should().Be(500_000m, "it is one balance");
        fundX.TotalCash.Should().Be(500_000m).And.Be(workspace.CashFinancing.TotalCash);
        fundY.TotalCash.Should().Be(500_000m);
        company.ReadinessSummary.Should().Contain($"Y-IB in {fundY.Label} (counted as X-IB in {FundX})");
        fundX.ReadinessSummary.Should().Contain($"X-IB in {FundX} (also linked as Y-IB in {fundY.Label})")
            .And.Contain("more than the company row");
        fundY.ReadinessSummary.Should().Contain($"Y-IB in {fundY.Label} (also linked as X-IB in {FundX})");
        company.ReadinessSummary.Should().NotContain("also linked as");
    }

    [Fact]
    public async Task AFundThatHoldsOnlyPaper_KeepsItsRow_AndTheCompanyRowNamesWhatItLeavesOut()
    {
        var bank = await CreateAsync(FundX, "X-BANK", AccountTypeDto.Bank);
        await _accounts.RecordBalanceSnapshotAsync(new(bank, Day, "USD", 40_000m, "bank"));
        var paper = await CreateAsync(FundY, "Y-PAPER", AccountTypeDto.Brokerage);
        await RecordAsync(paper, await LinkAsync(paper, "PA-1", "paper"), 100_000m);

        var rows = (await ReadAsync(FundX)).Reporting.CrossFundConsolidations!;

        var company = rows.Single(static row => row.Scope == CrossFundReportingConsolidationScopeDto.Company);
        company.TotalCash.Should().Be(40_000m);
        company.ReadinessSummary.Should().Contain("1 paper or test account(s) are left out of the totals: Y-PAPER in ");
        var fundY = rows.Single(static row => row.Scope == CrossFundReportingConsolidationScopeDto.Fund && row.Label != FundX);
        fundY.TotalCash.Should().Be(100_000m);
        fundY.ReadinessSummary.Should().Contain("Every balance here comes from a paper or test account.");
    }

    [Fact]
    public async Task FundCut_NamesTheAccountsItLeavesOut_AndCountsTheSameSourcesAsItsLiveView()
    {
        var bank = await CreateAsync(FundX, "X-BANK", AccountTypeDto.Bank);
        await _accounts.RecordBalanceSnapshotAsync(new(bank, Day, "USD", 40_000m, "bank", PendingSettlement: 0m));
        var paper = await CreateAsync(FundX, "X-PAPER", AccountTypeDto.Brokerage);
        await RecordAsync(paper, await LinkAsync(paper, "PA-1", "paper"), 100_000m);

        var reporting = (await ReadAsync(FundX)).Reporting;

        var cut = reporting.PortfolioCuts!.Single(static cut => cut.CutId == "fund:consolidated");
        cut.TotalCash.Should().Be(40_000m);
        cut.CashBasisNote.Should().Be("1 paper or test account(s) are left out of the totals: X-PAPER.");
        reporting.LivePortfolioViews!.Single(static view => view.ViewId == "live:fund:consolidated").SourceCount
            .Should().Be(cut.SourceCount).And.Be(1);
    }

    [Theory]
    [InlineData("paper", 40, "1 paper or test account(s) are left out of the totals: X-BROKER.")]
    [InlineData(null, 40, "1 account(s) hold a balance from an earlier broker link and are left out of the totals, because the new link has not synced yet: X-BROKER.")]
    [InlineData("live", 140, null)]
    public async Task AfterARelinkToLive_TheOldBalanceIsClassifiedByTheLinkItCameFrom(string? before, int expectedCash, string? note)
    {
        var bank = await CreateAsync(FundX, "X-BANK", AccountTypeDto.Bank);
        await _accounts.RecordBalanceSnapshotAsync(new(bank, Day, "USD", 40m, "bank"));
        var broker = await CreateAsync(FundX, "X-BROKER", AccountTypeDto.Brokerage);
        await RecordAsync(broker, await LinkAsync(broker, "PA-1", before), 100m);

        var live = await LinkAsync(broker, "U-1", "live");
        var waiting = (await ReadAsync(FundX)).CashFinancing;

        waiting.TotalCash.Should().Be(expectedCash);
        if (note is null)
            waiting.Highlights.Should().NotContain(static line => line.Contains("left out"));
        else
            waiting.Highlights.Should().Contain(note);

        await RecordAsync(broker, live, 7m, Day.AddDays(1));
        var synced = (await ReadAsync(FundX)).CashFinancing;
        synced.TotalCash.Should().Be(47m, "the new link's own balance counts as soon as it is recorded");
        synced.Highlights.Should().NotContain(static line => line.Contains("left out"));
    }

    [Fact]
    public async Task RelinkingOneOfTwoLinksToABrokerAccount_DoesNotCountTheAccountTwice()
    {
        var first = await CreateAsync(FundX, "X-1", AccountTypeDto.Brokerage);
        var second = await CreateAsync(FundX, "X-2", AccountTypeDto.Brokerage);
        foreach (var account in new[] { first, second })
            await RecordAsync(account, await LinkAsync(account, "U-1", "live"), 500m);

        await LinkAsync(second, "U-2", "live");

        (await ReadAsync(FundX)).CashFinancing.TotalCash.Should().Be(500m, "both rows still show account U-1's balance");
    }

    [Theory]
    [InlineData(false, 140, null)]
    [InlineData(true, 40, "1 account(s) are left out of the totals, because their saved broker link records could not be read: X-BROKER.")]
    public async Task ADamagedLinkRecord_OnlyAffectsABalanceTheCurrentLinkDidNotRead(bool relinked, int expectedCash, string? note)
    {
        var bank = await CreateAsync(FundX, "X-BANK", AccountTypeDto.Bank);
        await _accounts.RecordBalanceSnapshotAsync(new(bank, Day, "USD", 40m, "bank"));
        var broker = await CreateAsync(FundX, "X-BROKER", AccountTypeDto.Brokerage);
        await RecordAsync(broker, await LinkAsync(broker, "U-1", "live"), 100m);
        if (relinked)
            await LinkAsync(broker, "U-2", "live");
        await File.WriteAllTextAsync(Path.Combine(_root, "links", $"{broker:N}", "history", "damaged.json"), "{ not json");

        var cash = (await ReadAsync(FundX)).CashFinancing;

        cash.TotalCash.Should().Be(expectedCash);
        if (note is null)
            cash.Highlights.Should().NotContain(static line => line.Contains("left out"));
        else
            cash.Highlights.Should().Contain(note).And.NotContain(static line => line.Contains("not synced yet"));
    }

    [Fact]
    public async Task ASavedAgainLinkAndAnEarlySnapshot_AreNotMistakenForAnotherAccount()
    {
        var savedAgain = await CreateAsync(FundX, "X-AGAIN", AccountTypeDto.Brokerage);
        await RecordAsync(savedAgain, await LinkAsync(savedAgain, "U-1", environment: null), 10m);
        await LinkAsync(savedAgain, "U-1", environment: null);
        var early = await CreateAsync(FundX, "X-EARLY", AccountTypeDto.Brokerage);
        await _accounts.RecordBalanceSnapshotAsync(new(early, Day, "USD", 5m, "brokerage-sync:alpaca"));
        await LinkAsync(early, "U-2", environment: null);
        var neverLinked = await CreateAsync(FundX, "X-REQUEST", AccountTypeDto.Brokerage);
        await _accounts.RecordBalanceSnapshotAsync(new(neverLinked, Day, "USD", 2m, "brokerage-sync:alpaca", ExternalReference: "U-3"));

        (await ReadAsync(FundX)).CashFinancing.TotalCash.Should().Be(17m);
    }

    private Task<FundOperationsWorkspaceDto> ReadAsync(string fund)
        => _workspace.GetWorkspaceAsync(new FundOperationsWorkspaceQuery(fund, Currency: "USD"));

    private async Task<Guid> CreateAsync(string fund, string code, AccountTypeDto type, string? id = null)
    {
        var accountId = id is null ? Guid.NewGuid() : Guid.Parse(id);
        await _accounts.CreateAccountAsync(new CreateAccountRequest(accountId, type, code, "Synthetic account", "USD",
            new DateTimeOffset(2026, 10, 1, 0, 0, 0, TimeSpan.Zero), "tests",
            FundId: FundOperationsWorkspaceReadService.TranslateFundProfileId(fund)));
        return accountId;
    }

    private async Task<WorkstationBrokerageAccountLinkDto> LinkAsync(Guid account, string external, string? environment)
        => (await _sync.LinkAccountAsync(account, new BrokerageAccountLinkRequestDto("alpaca", external) { Environment = environment }))!;

    // The balance as the sync service records it, naming the link it was read through.
    private Task RecordAsync(Guid account, WorkstationBrokerageAccountLinkDto link, decimal cash, DateOnly? day = null)
        => _accounts.RecordBalanceSnapshotAsync(new(account, day ?? Day, "USD", cash,
            $"brokerage-sync:{link.ProviderId}:{link.LinkId:N}:disjoint-components-v2", SecuritiesMarketValue: 0m,
            PendingSettlement: 0m, ExternalReference: link.ExternalAccountId));

    public void Dispose()
    {
        _services.Dispose();
        if (Directory.Exists(_root))
            Directory.Delete(_root, recursive: true);
    }
}
