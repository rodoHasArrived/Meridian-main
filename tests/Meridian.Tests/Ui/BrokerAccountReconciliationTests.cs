using System.Text.Json;
using System.Text.Json.Serialization;
using FluentAssertions;
using Meridian.Contracts.FundStructure;
using Meridian.Contracts.SecurityMaster;
using Meridian.Contracts.Services;
using Meridian.Contracts.Tenancy;
using Meridian.Contracts.Workstation;
using Meridian.Execution.Events;
using Meridian.Execution.Sdk;
using Meridian.Ledger;
using Meridian.PortfolioRecords.Accounts;
using Meridian.Storage.Ledger;
using Meridian.Strategies.Services;
using Meridian.Ui.Shared.Services;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;

namespace Meridian.Tests.Ui;

/// <summary>
/// An account whose orders fill at the broker has no trading book, and its journals carry no lots or
/// currency detail. These post fills through the real lot book and posting consumer, then compare the
/// resulting journals with a retained broker sync.
/// </summary>
public sealed class BrokerAccountReconciliationTests : IAsyncDisposable
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter() }
    };

    private readonly string _root = Path.Combine(Path.GetTempPath(), "meridian-broker-reconciliation-" + Guid.NewGuid().ToString("N"));
    private readonly Guid _account = Guid.NewGuid(), _book = Guid.NewGuid(), _period = Guid.NewGuid(), _entity = Guid.NewGuid(),
        _fund = Guid.NewGuid(), _security = Guid.NewGuid();
    private readonly DateTimeOffset _now = DateTimeOffset.UtcNow.AddSeconds(-2);
    private DateTimeOffset _declaredAt;
    private readonly ISecurityMasterQueryService _securities = Substitute.For<ISecurityMasterQueryService>();
    private readonly ServiceProvider _services = new ServiceCollection().BuildServiceProvider();
    private BrokerFillLotBook _lots;
    private readonly List<LedgerJournalEntryRecord> _journals = [];
    private readonly List<FundAccountBrokerageFillDto> _brokerFills = [];
    private readonly List<FundAccountBrokerageCashTransactionDto> _brokerFees = [];
    private decimal _brokerCash = 5_380m;
    private decimal _brokerShares = 7m;
    private string _symbol = "AAPL";
    private DateTimeOffset _syncedAt;

    public BrokerAccountReconciliationTests()
    {
        _declaredAt = _now.AddHours(-2);
        _syncedAt = _now;
        using var empty = JsonDocument.Parse("{}");
        var terms = empty.RootElement.Clone();
        _securities.GetByIdAsync(_security, Arg.Any<CancellationToken>()).Returns(new SecurityDetailDto(_security, "Equity",
            SecurityStatusDto.Active, "Apple", "USD", terms, terms, [], [], 1, DateTimeOffset.MinValue, null)
        {
            Identifiers = [new SecurityIdentifierDto(SecurityIdentifierKind.Ticker, "AAPL", true, DateTimeOffset.MinValue, null)]
        });
        _securities.FindTickerOwnersAsync("AAPL", Arg.Any<DateTimeOffset>(), Arg.Any<DateTimeOffset>(), Arg.Any<CancellationToken>())
            .Returns([new SecurityIdentityClaim(_security, true)]);
        _securities.GetCorporateActionsAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>()).Returns([]);
        _lots = Declare();
        // Filled before the declaration, so its shares and cash are already in the opening balances.
        _brokerFills.Add(BrokerFill("before-declaration", "buy", 10m, 90m, _declaredAt.AddMinutes(-5)));
    }

    private BrokerFillLotBook Declare()
        => new(BrokerFillLotBook.DirectoryFor(_root, _book), new BrokerFillLotOptions
        {
            Accounts =
            [
                new()
                {
                    FinancialAccountId = _account.ToString("D"),
                    AsOf = _declaredAt,
                    Lots = [new() { Symbol = "AAPL", AcquiredAt = _declaredAt.AddDays(-30), Quantity = 10m, CostBasis = 900m }]
                }
            ]
        }, _securities)
        { LedgerBookId = _book };

    private async Task DeclareEarlierAsync(int days)
    {
        await _lots.DisposeAsync();
        _declaredAt = _now.AddDays(-days);
        _lots = Declare();
        _brokerFills[0] = _brokerFills[0] with { FilledAt = _declaredAt.AddMinutes(-5) };
    }

    private void CorporateAction(string type, int daysAgo, decimal? ratio = null, JsonElement? payload = null)
        => _securities.GetCorporateActionsAsync(_security, Arg.Any<CancellationToken>())
            .Returns([new CorporateActionDto(Guid.NewGuid(), _security, type, DateOnly.FromDateTime(_now.AddDays(-daysAgo).UtcDateTime),
                null, null, "USD", ratio, null, null, null, null, null, null) { Payload = payload }]);

    [Fact]
    public async Task PostedFillsAndOpeningBalances_MatchTheBrokerWithoutATradingBook()
    {
        await TradeAsync();

        var result = await RunAsync();

        result.Status.Should().Be("Matched", Explain(result));
        result.BreakIds.Should().BeEmpty();
        result.Sources.Single(source => source.Source == "oms").NotApplicableReason.Should().NotBeNull();
        var ledger = result.Sources.Single(source => source.Source == "ledger");
        ledger.Cash.Should().Be(5_380m);
        ledger.Positions.Should().ContainSingle().Which.Should().BeEquivalentTo(
            new { SecurityId = _security, Quantity = 7m, CostBasis = (decimal?)680m });
        result.Checks.Where(check => check.Measure is "cash" or "quantity")
            .Should().HaveCount(2).And.OnlyContain(check => check.Status == "Matched" && check.LeftSource == "ledger" && check.RightSource == "broker");
        result.Checks.Single(check => check.Measure == "cost-basis").Status.Should().Be("NotCompared",
            "the broker's average cost is not declared to follow FIFO");
        result.Checks.Count(check => check.Classification == "FillMatched").Should().Be(2);
    }

    [Fact]
    public async Task ComparableBrokerCost_IsStillCompared()
    {
        await TradeAsync();

        var result = await RunAsync(costConvention: ThreeWayReconciliationOptions.SupportedBasisConvention);

        result.Checks.Single(check => check.Measure == "cost-basis").Should().BeEquivalentTo(
            new { Status = "Break", LeftAmount = (decimal?)680m, RightAmount = (decimal?)693m });
    }

    [Fact]
    public async Task SeveralUnbookedFees_AreSuggestedOneAtATimeUntilCashAgrees()
    {
        await TradeAsync();
        _brokerFees.Add(Fee("fee-new", -0.03m, _now.AddMinutes(-10)));
        _brokerFees.Add(Fee("fee-old", -0.02m, _now.AddMinutes(-40)));
        _brokerFees.Add(Fee("fee-before-declaration", -9m, _declaredAt.AddMinutes(-1)));
        _brokerCash -= 0.05m;

        var first = await RunAsync("first");

        first.Status.Should().Be("Breaks", Explain(first));
        first.AdjustmentProposals.Should().ContainSingle().Which.Should().BeEquivalentTo(
            new { Status = "Ready", Amount = (decimal?)0.02m, EvidenceIds = new[] { "fee-old" } });

        PostFee("fee-old", 0.02m);
        var second = await RunAsync("second");
        second.AdjustmentProposals.Should().ContainSingle().Which.Should().BeEquivalentTo(
            new { Status = "Ready", Amount = (decimal?)0.03m, EvidenceIds = new[] { "fee-new" } });

        PostFee("fee-new", 0.03m);
        var third = await RunAsync("third");
        third.Status.Should().Be("Matched", Explain(third));
        third.AdjustmentProposals.Should().BeEmpty();
    }

    [Fact]
    public async Task FeesThatDoNotExplainTheWholeDifference_AreNotSuggested()
    {
        await TradeAsync();
        _brokerFees.Add(Fee("fee-1", -0.02m, _now.AddMinutes(-40)));
        _brokerFees.Add(Fee("fee-2", -0.03m, _now.AddMinutes(-10)));
        _brokerCash -= 1.05m;

        var result = await RunAsync();

        result.AdjustmentProposals.Should().ContainSingle().Which.Status.Should().Be("InsufficientEvidence");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task DateOnlyFeeOnTheDeclarationDay_IsSuggestedOnlyWhenTheDifferenceNeedsIt(bool charged)
    {
        await TradeAsync();
        var declaredOn = Meridian.Contracts.Domain.Models.UsEquityTradeDate.CalendarDate(_declaredAt);
        _brokerFees.Add(Fee("fee-same-day", -0.02m, new(declaredOn.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero)));
        _brokerFees.Add(Fee("fee-day-before", -9m, new(declaredOn.AddDays(-1).ToDateTime(TimeOnly.MinValue), TimeSpan.Zero)));
        _brokerFees.Add(Fee("fee-later", -0.03m, _now.AddMinutes(-10)));
        _brokerCash -= charged ? 0.05m : 0.03m;

        var proposal = (await RunAsync()).AdjustmentProposals.Should().ContainSingle().Which;

        proposal.Status.Should().Be("Ready");
        proposal.EvidenceIds.Should().Equal(charged ? "fee-same-day" : "fee-later");
        proposal.Description.Contains("confirm that the opening cash", StringComparison.Ordinal).Should().Be(charged);
    }

    [Fact]
    public async Task SplitAfterTheDeclaration_StillMatches()
    {
        await DeclareEarlierAsync(days: 6);
        CorporateAction(CorporateActionEventTypes.StockSplit, daysAgo: 3, ratio: 2m);
        _brokerShares = 17m; // 10 become 20, then 5 bought and 8 sold

        await TradeAsync();
        var result = await RunAsync();

        result.Status.Should().Be("Matched", Explain(result));
        result.Sources.Single(source => source.Source == "ledger").Positions.Should().ContainSingle()
            .Which.Should().BeEquivalentTo(new { Quantity = 17m, CostBasis = (decimal?)1_040m });
    }

    [Fact]
    public async Task TickerChangeAfterTheDeclaration_StillMatches()
    {
        await DeclareEarlierAsync(days: 6);
        var payload = JsonSerializer.SerializeToElement(new Dictionary<string, string>
        {
            [CorporateActionPayloads.SourceSymbol] = "AAPL",
            [CorporateActionPayloads.SuccessorSymbol] = "NEWCO"
        });
        CorporateAction(CorporateActionEventTypes.SymbolChange, daysAgo: 3, payload: payload);
        _securities.FindTickerOwnersAsync("NEWCO", Arg.Any<DateTimeOffset>(), Arg.Any<DateTimeOffset>(), Arg.Any<CancellationToken>())
            .Returns([new SecurityIdentityClaim(_security, true)]);
        _symbol = "NEWCO";

        await TradeAsync();
        var result = await RunAsync();

        result.Status.Should().Be("Matched", Explain(result));
    }

    [Fact]
    public async Task UnpostedRoundTrip_IsReportedAsMissingFills()
    {
        await TradeAsync();
        foreach (var (side, at) in new[] { (OrderSide.Buy, 30), (OrderSide.Sell, 20) })
        {
            // Same price as the oldest lot, so shares, cost and cash all still agree.
            var fill = Trade(side, 1m, 90m, at);
            await _lots.ResolveAsync(fill, _security);
            _brokerFills.Add(BrokerFill(fill.BrokerActivityId!, side == OrderSide.Buy ? "buy" : "sell", 1m, 90m, fill.OccurredAt));
        }

        var result = await RunAsync();

        result.Status.Should().Be("Breaks", Explain(result));
        result.Checks.Where(check => check.Status == "Break").Select(check => check.Classification)
            .Should().BeEquivalentTo("MissingFillInLedger", "MissingFillInLedger");
    }

    [Fact]
    public async Task TradePlacedOutsideMeridian_IsNamedAsTheMissingFill()
    {
        await TradeAsync();
        _brokerFills.Add(BrokerFill("outside", "buy", 1m, 100m, _now.AddMinutes(-20)));
        _brokerShares += 1m;
        _brokerCash -= 100m;

        var result = await RunAsync();

        result.Status.Should().Be("Breaks", Explain(result));
        result.Checks.Where(check => check.Status == "Break").Select(check => check.Classification)
            .Should().BeEquivalentTo("CashDifference", "PositionQuantityMismatch", "MissingFillInLedger");
        result.BreakIds.Should().HaveCount(3);
    }

    [Fact]
    public async Task OpeningSecuritiesNeverJournaled_BlocksInsteadOfTrustingTheDeclaration()
    {
        await TradeAsync(openingSecurities: false);

        var result = await RunAsync();

        result.Status.Should().Be("Blocked");
        result.Sources.Single(source => source.Source == "ledger").CoverageFailures
            .Should().ContainSingle().Which.Should().Contain("does not equal its retained broker lots");
    }

    [Fact]
    public async Task FillGivenLotsButNotYetPosted_Blocks()
    {
        await TradeAsync();
        await _lots.ResolveAsync(Trade(OrderSide.Buy, 1m, 100m, 30), _security);

        (await RunAsync()).Status.Should().Be("Blocked");
    }

    [Fact]
    public async Task JournalWithoutCurrencyDetailThatIsNotABrokerFill_StillBlocks()
    {
        await TradeAsync();
        Append(Entry("Hand entry", null, LedgerAccounts.CommissionExpenseFor(Id), LedgerAccounts.CashFor(Id), 1m, currency: false));
        _brokerCash -= 1m;

        var result = await RunAsync();

        result.Status.Should().Be("Blocked");
        result.Sources.Single(source => source.Source == "ledger").CoverageFailures
            .Should().ContainSingle().Which.Should().Contain("currency evidence");
    }

    [Fact]
    public async Task StaleBrokerSync_Blocks()
    {
        await TradeAsync();
        _syncedAt = _now.AddMinutes(-45);

        (await RunAsync()).Status.Should().Be("Blocked");
    }

    [Fact]
    public async Task AccountWithoutBrokerLots_StillRequiresTheTradingBook()
    {
        await TradeAsync();

        var result = await RunAsync(withBrokerLots: false);

        result.Status.Should().Be("Blocked");
        result.Checks.Single(check => check.CheckId == "coverage:oms").Status.Should().Be("Blocked");
    }

    public async ValueTask DisposeAsync()
    {
        await _lots.DisposeAsync();
        await _services.DisposeAsync();
        if (Directory.Exists(_root))
            Directory.Delete(_root, recursive: true);
    }

    private string Id => _account.ToString("D");

    /// <summary>Opens with 5,000 cash and 10 shares costing 900, buys 5 at 100, then sells 8 at 110.</summary>
    private async Task TradeAsync(bool openingSecurities = true)
    {
        Append(Entry("Opening cash", null, LedgerAccounts.CashFor(Id), LedgerAccounts.CapitalAccountFor(Id), 5_000m));
        if (openingSecurities)
            Append(Entry("Opening securities", null, LedgerAccounts.Securities(LedgerSecurityKey.Unresolved("AAPL"), Id),
                LedgerAccounts.CapitalAccountFor(Id), 900m));

        var buy = Trade(OrderSide.Buy, 5m, 100m, 60);
        var sell = Trade(OrderSide.Sell, 8m, 110m, 50);
        var context = new TradeFillLedgerPostingContext("broker-lots", Guid.NewGuid(), _period, _book);
        var gate = Substitute.For<ISecurityValidationGateService>();
        gate.ValidateSymbolAsync(default!, default, default, default, default, default)
            .ReturnsForAnyArgs(call => new SecurityValidationGateResultDto(call.ArgAt<SecurityValidationWorkflowDto>(1), "AAPL", _security,
                IsResolved: true, IsBlocked: false, Report: new SecurityValidationReportDto(_security, "Security", _now, false, 0, 0, []), Snapshot: null));
        await using var handoff = new WalTradeFillPostingStore(
            new TradeFillPostingStoreOptions(Path.Combine(_root, "handoff"), context), NullLogger<WalTradeFillPostingStore>.Instance);
        await using var journal = new FileTradeFillLedgerJournalStore(Path.Combine(_root, "journal"), context.PostingScope, policy: null);
        await using (var consumer = LedgerPostingConsumer.CreateWithAccountingAdapter(
            FileTradeFillLedger.CreatePostingTarget(journal), NullLogger<LedgerPostingConsumer>.Instance, handoff, context,
            automatedAccounting: null, requireCurrentAccountingEvidence: true, securityValidationGate: gate,
            drainTimeout: TimeSpan.FromSeconds(30), lotEvidence: _lots))
        {
            await consumer.PublishAsync(buy);
            await consumer.PublishAsync(sell);
        }

        (await handoff.LoadPendingAsync()).Should().BeEmpty();
        foreach (var entry in (await journal.LoadLedgerAsync()).Journal)
            Append(entry);
        _brokerFills.Add(BrokerFill(buy.BrokerActivityId!, "buy", 5m, 100m, buy.OccurredAt));
        _brokerFills.Add(BrokerFill(sell.BrokerActivityId!, "sell", 8m, 110m, sell.OccurredAt));
    }

    private TradeExecutedEvent Trade(OrderSide side, decimal quantity, decimal price, int minutesAgo)
        => new(Guid.NewGuid(), $"order-{minutesAgo}", _symbol, side, quantity, price, 0m, 0m, 0m, _now.AddMinutes(-minutesAgo), Id)
        {
            AccountingEvidenceVersion = 1,
            BrokerActivityId = $"activity-{minutesAgo}"
        };

    private FundAccountBrokerageFillDto BrokerFill(string id, string side, decimal quantity, decimal price, DateTimeOffset at)
        => new(id, "broker-order-" + id, _symbol, side, quantity, price, at);

    private static FundAccountBrokerageCashTransactionDto Fee(string id, decimal amount, DateTimeOffset at)
        => new(id, "FEE", amount, "USD", at);

    private void PostFee(string id, decimal amount)
        => Append(Entry("Broker fee", id, LedgerAccounts.CommissionExpenseFor(Id), LedgerAccounts.CashFor(Id), amount));

    private JournalEntry Entry(string description, string? externalId, LedgerAccount debit, LedgerAccount credit, decimal amount, bool currency = true)
    {
        var id = Guid.NewGuid();
        return new(id, _declaredAt, description,
        [
            new(Guid.NewGuid(), id, _declaredAt, debit, amount, 0m, description, null, currency ? new("USD", "USD", amount, 0m, 1m) : null),
            new(Guid.NewGuid(), id, _declaredAt, credit, 0m, amount, description, null, currency ? new("USD", "USD", 0m, amount, 1m) : null)
        ], new(FinancialAccountId: Id, Tags: externalId is null ? null : new Dictionary<string, string> { ["externalTransactionId"] = externalId }));
    }

    private void Append(JournalEntry entry)
        => _journals.Add(new(entry, _book, _period, null, null, _journals.Count + 1, entry.Timestamp));

    private async Task<ThreeWayReconciliationResultDto> RunAsync(string operation = "run", bool withBrokerLots = true, string costConvention = "Unknown")
    {
        var options = new ThreeWayReconciliationOptions
        {
            RootDirectory = Path.Combine(_root, "comparisons-" + operation),
            BrokerCostBasisConvention = costConvention
        };
        var evidence = new FileThreeWayReconciliationEvidenceStore(options);
        var tenancy = Substitute.For<IFundProfileTenancyRegistry>();
        tenancy.ResolveAsync("profile", Arg.Any<CancellationToken>()).Returns(new FundProfileOwnership("profile", "tenant", "company"));
        var resolver = Substitute.For<ISecurityResolver>();
        resolver.ResolveAsync(Arg.Any<ResolveSecurityRequest>(), Arg.Any<CancellationToken>()).Returns((Guid?)_security);
        var accounts = Substitute.For<IAccountQueryService>();
        accounts.GetAccountAsync(_account, Arg.Any<CancellationToken>()).Returns(new AccountSummaryDto(_account,
            AccountTypeDto.Brokerage, _entity, _fund, null, null, "BROKER", "Broker account", "USD", "synthetic",
            true, _now.AddDays(-1), null, null, null, null, "live-run"));
        var reader = new ThreeWayReconciliationSourceReader(await BrokerageAsync(), evidence, options, accounts, Ledger(),
            tenancy, oms: null, resolver, brokerLots: withBrokerLots ? _lots : null);
        return await new ThreeWayReconciliationService(reader, evidence, new FileReconciliationBreakQueueRepository(
                Path.Combine(_root, "queue-" + operation), NullLogger<FileReconciliationBreakQueueRepository>.Instance), options)
            .RunAsync(_account, new("tenant", "company"), new(_book, _period, operation));
    }

    private ILedgerJournalStore Ledger()
    {
        var ledger = Substitute.For<ILedgerJournalStore, ILedgerOpenPositionReportingSnapshotSource>();
        var date = DateOnly.FromDateTime(_now.UtcDateTime);
        var period = new LedgerAccountingPeriod(_period, _book, date.Year, date.Month, "Period", date.AddDays(-7), date.AddDays(1), "Open", _now, null, 1);
        ledger.GetLedgerBookAsync(_book, Arg.Any<CancellationToken>()).Returns(new LedgerBookRecord(_book,
            "profile", _fund, FundStructureNodeKindDto.Fund, "USD book", "USD", _now, _now));
        ledger.GetPeriodAsync(_period, Arg.Any<CancellationToken>()).Returns(period);
        // The database reports each account that carries cost without rows in its lot table.
        var blockers = _journals.SelectMany(journal => journal.Entry.Lines).Select(line => line.Account)
            .Where(account => account.Name == "Securities").Distinct()
            .Select(account => new LedgerReportingInventoryCoverageBlocker(account, "Canonical open basis does not reconcile.")).ToArray();
        ((ILedgerOpenPositionReportingSnapshotSource)ledger).CaptureOpenPositionReportingSnapshotAsync(
                Arg.Any<LedgerJournalEntryQuery>(), _period, Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                var cutoff = call.Arg<LedgerJournalEntryQuery>().OccurredTo!.Value;
                return new LedgerReportingSnapshot(_journals.ToArray(), [], period)
                {
                    OpenPositions = new(DateOnly.FromDateTime(cutoff.UtcDateTime), [], []) { CutoffUtc = cutoff, CoverageBlockers = blockers }
                };
            });
        return ledger;
    }

    private async Task<BrokeragePortfolioSyncService> BrokerageAsync()
    {
        var root = Path.Combine(_root, "broker");
        var path = Path.Combine(root, "projections", _account.ToString("N"), "current.json");
        var history = Path.Combine(root, "activity-history", $"{_account:N}.json");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        Directory.CreateDirectory(Path.GetDirectoryName(history)!);
        // The latest sync holds no activity; everything the account did is in the retained history.
        await File.WriteAllTextAsync(path, JsonSerializer.Serialize(new FundAccountBrokerageSyncActivityDto(_account,
            new(_account, "synthetic", "external-1", "Broker account", _now),
            new(_account, "synthetic", "external-1", WorkstationBrokerageSyncHealth.Healthy, true, false, _syncedAt, _syncedAt, null, 1, 0, 0, 0, 0, []),
            new(_brokerCash, _brokerCash + 700m, _brokerCash, "USD", 0m),
            [new(_symbol, _brokerShares, 99m, 100m, 700m, 0m, "us_equity",
                new(_security, "Apple", "Equity", "USD", SecurityStatusDto.Active, "AAPL"), Currency: "USD")],
            [], [], [], _syncedAt, "urn:synthetic:broker-observation", path), JsonOptions));
        await File.WriteAllTextAsync(history, JsonSerializer.Serialize(new
        {
            FundAccountId = _account,
            ProviderId = "synthetic",
            ExternalAccountId = "external-1",
            UpdatedAt = _syncedAt,
            Fills = _brokerFills,
            CashTransactions = _brokerFees,
            CorporateActions = Array.Empty<FundAccountBrokerageCorporateActionDto>()
        }, JsonOptions));
        return new(new BrokeragePortfolioSyncOptions(root, TimeSpan.FromMinutes(30), "synthetic"),
            [], [], [], _services, NullLogger<BrokeragePortfolioSyncService>.Instance);
    }

    private static string Explain(ThreeWayReconciliationResultDto result)
        => string.Join(" | ", result.Checks.Where(check => check.Status is "Blocked" or "Break").Select(check => $"{check.CheckId}: {check.Explanation}"));
}
