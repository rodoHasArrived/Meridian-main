using System.Text.Json;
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
    private static readonly DateOnly PastDay = new(2026, 11, 15);
    private readonly LinkClock _clock = new();
    private readonly string _root = Path.Combine(Path.GetTempPath(), "meridian-linked-money-tests", Guid.NewGuid().ToString("N"));
    private readonly InMemoryFundAccountService _accounts = new();
    private readonly ServiceProvider _services;
    private readonly BrokeragePortfolioSyncService _sync;
    private readonly FundOperationsWorkspaceReadService _workspace;

    public LinkedAccountMoneyTests()
    {
        Directory.CreateDirectory(_root);
        _services = new ServiceCollection().AddSingleton<IFundAccountService>(_accounts)
            .AddSingleton<TimeProvider>(_clock).BuildServiceProvider();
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
        var entity = Guid.NewGuid();
        var x = await CreateAsync(FundX, "X-IB", AccountTypeDto.Brokerage, "aaaaaaaa-0000-0000-0000-000000000001", entity);
        var y = await CreateAsync(FundY, "Y-IB", AccountTypeDto.Brokerage, "bbbbbbbb-0000-0000-0000-000000000001", entity);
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
        const string repeated = "1 account(s) repeat a broker account that is already counted and are left out of the totals.";
        company.ReadinessSummary.Should().Contain(repeated).And.NotContain("a link outside this row");
        fundX.ReadinessSummary.Should().Contain("outside this row: X-IB (shared with 1 account in another fund). ")
            .And.Contain("more than the company row");
        fundY.ReadinessSummary.Should().Contain("1 account(s) share a broker account with a link outside this row. ");
        rows.Single(static row => row.Scope == CrossFundReportingConsolidationScopeDto.Entity).ReadinessSummary
            .Should().Contain(repeated, "the entity spans two funds");

        // The reader was authorized for fund X only, on the screen and in every export format.
        var export = await _workspace.GetStructuredReportingExportAsync(new(FundX, "cross-fund-consolidation", Currency: "USD"));
        export.Rows.Should().HaveCount(rows.Count);
        export.Rows.SelectMany(static row => row.Values).Should().NotContain(static value => value != null && value.Contains("Y-IB"));
        rows.Where(row => row != fundX).Select(static row => row.ReadinessSummary).Should().OnlyContain(static text => !text.Contains("-IB"));
    }

    [Theory]
    [InlineData(AccountTypeDto.Custody)]
    [InlineData(AccountTypeDto.Bank)]
    [InlineData(AccountTypeDto.Other)]
    public async Task OneBrokerAccountLinkedToAnotherAccountType_IsCountedOnce_AndKeepsItsMarginDebit(AccountTypeDto type)
    {
        var broker = await CreateAsync(FundX, "X-IB", AccountTypeDto.Brokerage);
        var brokerLink = await LinkAsync(broker, "U-1", "live");
        await RecordAsync(broker, brokerLink, 500m, Day.AddDays(-1));
        await RetainMarginDebitAsync(broker, brokerLink, 70m);
        var other = await CreateAsync(FundX, "X-OTHER", type);
        await RecordAsync(other, await LinkAsync(other, "U-1", "live"), 480m);

        var cash = (await ReadAsync(FundX)).CashFinancing;

        cash.TotalCash.Should().Be(480m, "it is one balance, and this one is the latest");
        cash.Highlights.Should().Contain("1 account(s) repeat a broker account that is already counted and are left out of the totals: X-IB (counted as X-OTHER).");
        cash.MarginBalance.Should().Be(70m, "only the brokerage account can carry the broker account's loan");
    }

    [Fact]
    public async Task ACustodyAccountLinkedToAPaperAccount_IsNotRealMoney()
    {
        var bank = await CreateAsync(FundX, "X-BANK", AccountTypeDto.Bank);
        await _accounts.RecordBalanceSnapshotAsync(new(bank, Day, "USD", 40m, "bank"));
        var custody = await CreateAsync(FundX, "X-CUSTODY", AccountTypeDto.Custody);
        await RecordAsync(custody, await LinkAsync(custody, "PA-1", "paper"), 100_000m);

        var cash = (await ReadAsync(FundX)).CashFinancing;

        cash.TotalCash.Should().Be(40m);
        cash.Highlights.Should().Contain("1 paper or test account(s) are left out of the totals: X-CUSTODY.");
        cash.MarginPositions.Should().BeEmpty("a custody account carries no margin debit");
    }

    [Fact]
    public async Task APastHeadline_KeepsAnAccountThatOnlyLaterJoinedAnothersBrokerAccount()
    {
        _clock.Now = At(2026, 11, 1);
        var first = await CreateAsync(FundX, "X-1", AccountTypeDto.Brokerage);
        var second = await CreateAsync(FundX, "X-2", AccountTypeDto.Brokerage);
        await RecordAsync(first, await LinkAsync(first, "U-1", "live"), 100m, PastDay);
        await RecordAsync(second, await LinkAsync(second, "U-2", "live"), 40m, PastDay);
        _clock.Now = At(2026, 12, 1);
        await RecordAsync(second, await LinkAsync(second, "U-1", "live"), 100m, new DateOnly(2026, 12, 2));

        var past = await ReadHeadlineAsync(PastDay);
        past.Amount.Should().Be(140m, "on that day they were two broker accounts");
        past.Observations.Should().HaveCount(2);
        past.Notes.Should().BeNull();

        var now = await ReadHeadlineAsync(null);
        now.Amount.Should().Be(100m);
        now.Notes.Should().ContainSingle().Which.Should().Contain("X-1 (counted as X-2)");
    }

    [Fact]
    public async Task APastHeadline_LeavesOutABalanceThatWasPaperThen_AndSaysSo()
    {
        _clock.Now = At(2026, 11, 1);
        var bank = await CreateAsync(FundX, "X-BANK", AccountTypeDto.Bank);
        await _accounts.RecordBalanceSnapshotAsync(new(bank, PastDay, "USD", 40m, "bank"));
        var broker = await CreateAsync(FundX, "X-BROKER", AccountTypeDto.Brokerage);
        await RecordAsync(broker, await LinkAsync(broker, "PA-1", "paper"), 1_000m, PastDay);
        _clock.Now = At(2026, 12, 1);
        await RecordAsync(broker, await LinkAsync(broker, "U-1", "live"), 500m, new DateOnly(2026, 12, 2));

        var past = await ReadHeadlineAsync(PastDay);

        past.Amount.Should().Be(40m);
        past.Notes.Should().Equal("1 paper or test account(s) are left out of the totals: X-BROKER.");
        (await ReadHeadlineAsync(null)).Amount.Should().Be(540m);
    }

    [Fact]
    public async Task APastHeadline_WithoutRetainedLinks_KeepsTheMoneyAndSaysWhatIsUnknown()
    {
        _clock.Now = At(2026, 11, 1);
        var bank = await CreateAsync(FundX, "X-BANK", AccountTypeDto.Bank);
        await _accounts.RecordBalanceSnapshotAsync(new(bank, PastDay, "USD", 40m, "bank"));
        var broker = await CreateAsync(FundX, "X-BROKER", AccountTypeDto.Brokerage);
        await RecordAsync(broker, await LinkAsync(broker, "U-1", "live"), 100m, PastDay);
        _clock.Now = At(2026, 12, 1);
        await LinkAsync(broker, "U-2", "live");
        await File.WriteAllTextAsync(Path.Combine(_root, "links", $"{broker:N}", "history", "damaged.json"), "{ not json");

        var past = await ReadHeadlineAsync(PastDay);

        past.Amount.Should().Be(140m);
        past.Notes.Should().ContainSingle().Which.Should().StartWith("1 account(s) are counted although the broker link").And.EndWith(": X-BROKER.");
    }

    [Theory]
    [InlineData("paper")]
    [InlineData("live")]
    public async Task APastHeadline_IgnoresAnAccountOpenedLater(string environment)
    {
        await CreateBankWithPastBalanceAsync();
        _clock.Now = At(2026, 12, 1);
        var broker = await CreateAsync(FundX, "X-BROKER", AccountTypeDto.Brokerage, from: At(2026, 12, 1));
        await RecordAsync(broker, await LinkAsync(broker, "U-1", environment), 100m, new DateOnly(2026, 12, 2));

        var past = await ReadHeadlineAsync(PastDay);

        past.Amount.Should().Be(40m, "the account did not exist on that day");
        past.UnavailableReason.Should().BeNull();
        past.Notes.Should().BeNull();
    }

    [Theory]
    [InlineData(false, null)]
    [InlineData(true, "paper")]
    [InlineData(true, null)]
    public async Task APastHeadline_LeavesOutAPaperAccountWithoutABalanceThen(bool linkedBefore, string? before)
    {
        _clock.Now = At(2026, 11, 1);
        await CreateBankWithPastBalanceAsync();
        var paper = await CreateAsync(FundX, "X-PAPER", AccountTypeDto.Brokerage);
        if (linkedBefore)
            await LinkAsync(paper, "PA-1", before);
        _clock.Now = At(2026, 12, 1);
        await RecordAsync(paper, await LinkAsync(paper, "PA-1", "paper"), 1_000m, new DateOnly(2026, 12, 2));

        var past = await ReadHeadlineAsync(PastDay);

        past.Amount.Should().Be(40m);
        past.Notes.Should().Equal("1 paper or test account(s) are left out of the totals: X-PAPER.");
    }

    [Fact]
    public async Task APastHeadline_LeavesOutABankTestAccountWithoutABalanceThen()
    {
        await CreateBankWithPastBalanceAsync();
        var test = await CreateAsync(FundX, "X-TEST", AccountTypeDto.Bank);
        await _accounts.RecordBalanceSnapshotAsync(new(test, Day, "USD", 1_000m, BankBalanceEvidence.ValidatedPlaidTestSource));

        var past = await ReadHeadlineAsync(PastDay);

        past.Amount.Should().Be(40m);
        past.Notes.Should().Equal("1 paper or test account(s) are left out of the totals: X-TEST.");
    }

    [Theory]
    [InlineData(null, "live")]
    [InlineData("live", "live")]
    [InlineData("live", "paper")]
    public async Task APastHeadline_StaysUnavailable_WhenARealAccountHadNoBalanceThen(string? before, string after)
    {
        _clock.Now = At(2026, 11, 1);
        await CreateBankWithPastBalanceAsync();
        var broker = await CreateAsync(FundX, "X-BROKER", AccountTypeDto.Brokerage);
        if (before is not null)
            await LinkAsync(broker, "U-1", before);
        _clock.Now = At(2026, 12, 1);
        await RecordAsync(broker, await LinkAsync(broker, "U-2", after), 100m, new DateOnly(2026, 12, 2));

        var past = await ReadHeadlineAsync(PastDay);

        past.Amount.Should().BeNull("the account existed and what it held is unknown");
        past.UnavailableReason.Should().Contain("lacks a balance observation");
    }

    [Fact]
    public async Task APastHeadline_IncludesAnAccountClosedSince()
    {
        foreach (var (code, cash) in new[] { ("X-OPEN", 40m), ("X-CLOSED", 60m) })
        {
            var bank = await CreateAsync(FundX, code, AccountTypeDto.Bank);
            await _accounts.RecordBalanceSnapshotAsync(new(bank, PastDay, "USD", cash, "bank"));
            if (code == "X-CLOSED")
                await _accounts.DeactivateAccountAsync(bank, "tests");
        }

        (await ReadHeadlineAsync(PastDay)).Amount.Should().Be(100m);
        (await ReadHeadlineAsync(null)).Amount.Should().Be(40m);
    }

    [Fact]
    public async Task AFundThatHoldsOnlyPaper_KeepsItsRow_AndTheCompanyRowCountsWhatItLeavesOut()
    {
        var bank = await CreateAsync(FundX, "X-BANK", AccountTypeDto.Bank);
        await _accounts.RecordBalanceSnapshotAsync(new(bank, Day, "USD", 40_000m, "bank"));
        var paper = await CreateAsync(FundY, "Y-PAPER", AccountTypeDto.Brokerage);
        await RecordAsync(paper, await LinkAsync(paper, "PA-1", "paper"), 100_000m);

        var rows = (await ReadAsync(FundX)).Reporting.CrossFundConsolidations!;

        var company = rows.Single(static row => row.Scope == CrossFundReportingConsolidationScopeDto.Company);
        company.TotalCash.Should().Be(40_000m);
        company.ReadinessSummary.Should().Contain("1 paper or test account(s) are left out of the totals.");
        rows.Should().OnlyContain(static row => !row.ReadinessSummary.Contains("Y-PAPER"));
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

    private async Task<FundAccountHeadlineDto> ReadHeadlineAsync(DateOnly? day)
        => (await _workspace.GetWorkspaceAsync(new FundOperationsWorkspaceQuery(FundX,
            AsOf: day is { } date ? At(date.Year, date.Month, date.Day) : null, Currency: "USD"))).Workspace.AccountHeadline!;

    private async Task CreateBankWithPastBalanceAsync()
        => await _accounts.RecordBalanceSnapshotAsync(new(
            await CreateAsync(FundX, "X-BANK", AccountTypeDto.Bank), PastDay, "USD", 40m, "bank"));

    private static DateTimeOffset At(int year, int month, int day) => new(year, month, day, 12, 0, 0, TimeSpan.Zero);

    // What the broker last reported for the link, as a sync retains it.
    private async Task RetainMarginDebitAsync(Guid account, WorkstationBrokerageAccountLinkDto link, decimal debit)
    {
        var at = link.LinkedAt.AddMinutes(1);
        var path = Path.Combine(Directory.CreateDirectory(Path.Combine(_root, "projections", $"{account:N}")).FullName, "current.json");
        var status = new WorkstationBrokerageSyncStatusDto(account, link.ProviderId, link.ExternalAccountId, WorkstationBrokerageSyncHealth.Healthy,
            true, false, at, at, null, 0, 0, 0, 0, 0, [])
        { LinkId = link.LinkId, Environment = link.Environment };
        var retained = new FundAccountBrokerageSyncActivityDto(account, link, status, null, [], [], [], [], at, string.Empty, path)
        {
            AccountState = BrokerReportedAccountState.NotReported(account, link, at) with { Currency = "USD", ReportedAt = at, MarginDebit = debit }
        };
        await File.WriteAllTextAsync(path, JsonSerializer.Serialize(retained, new JsonSerializerOptions(JsonSerializerDefaults.Web)));
    }

    private async Task<Guid> CreateAsync(string fund, string code, AccountTypeDto type, string? id = null, Guid? entity = null,
        DateTimeOffset? from = null)
    {
        var accountId = id is null ? Guid.NewGuid() : Guid.Parse(id);
        await _accounts.CreateAccountAsync(new CreateAccountRequest(accountId, type, code, "Synthetic account", "USD",
            from ?? new DateTimeOffset(2026, 10, 1, 0, 0, 0, TimeSpan.Zero), "tests",
            FundId: FundOperationsWorkspaceReadService.TranslateFundProfileId(fund), EntityId: entity));
        return accountId;
    }

    private async Task<WorkstationBrokerageAccountLinkDto> LinkAsync(Guid account, string external, string? environment)
        => (await _sync.LinkAccountAsync(account, new BrokerageAccountLinkRequestDto("alpaca", external) { Environment = environment }))!;

    // The balance as the sync service records it, naming the link it was read through.
    private Task RecordAsync(Guid account, WorkstationBrokerageAccountLinkDto link, decimal cash, DateOnly? day = null)
        => _accounts.RecordBalanceSnapshotAsync(new(account, day ?? Day, "USD", cash,
            $"brokerage-sync:{link.ProviderId}:{link.LinkId:N}:disjoint-components-v2", SecuritiesMarketValue: 0m,
            PendingSettlement: 0m, ExternalReference: link.ExternalAccountId));

    // Links are dated by this clock; the workspace itself reads the real one.
    private sealed class LinkClock : TimeProvider
    {
        public DateTimeOffset? Now { get; set; }

        public override DateTimeOffset GetUtcNow() => Now ?? base.GetUtcNow();
    }

    public void Dispose()
    {
        _services.Dispose();
        if (Directory.Exists(_root))
            Directory.Delete(_root, recursive: true);
    }
}
