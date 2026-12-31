using Meridian.ProviderSdk;
using Meridian.Execution.Sdk;
using FluentAssertions;
using Meridian.Contracts.FundStructure;
using Meridian.Contracts.Ledger;
using Meridian.Contracts.Operations;
using Meridian.Contracts.Tenancy;
using Meridian.Contracts.Workstation;
using Meridian.Ledger;
using Meridian.PortfolioRecords.FundAccounts;
using Meridian.Storage.Ledger;
using Meridian.Strategies.Services;
using Meridian.Tests.TestHelpers;
using Meridian.Ui.Shared.Services;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using NSubstitute;

namespace Meridian.Tests.Ui;

/// <summary>
/// The daily broker-to-ledger comparison may report a match only when independent evidence was
/// compared, must survive a failed attempt, and must give every break its own case each day.
/// </summary>
public sealed partial class ProviderLedgerReconciliationServiceTests
{
    [Fact]
    public async Task BrokerReportedBalanceAlone_BlocksInsteadOfMatchingTheBrokerWithItself()
    {
        var root = CreateTempRoot();
        try
        {
            await using var fixture = await CreateFixtureAsync(root, includeSecurityLookup: true, recordInternalSnapshot: false);
            (await fixture.AccountService.GetLatestBalanceSnapshotAsync(fixture.AccountId))!.Source
                .Should().StartWith("brokerage-sync:", "the sync writes the broker's balance into the account history");

            var detail = await fixture.RunReconciliationAsync(fixture.AccountId);

            detail.Summary.Status.Should().Be(ProviderLedgerReconciliationStatusDto.Blocked);
            detail.Breaks.Should().ContainSingle(row => row.Code == "INTERNAL_LEDGER_SNAPSHOT_MISSING")
                .Which.Reason.Should().Contain("reported by the institution itself");
            detail.Checks.Should().NotContain(check => check.CheckId == "cash-balance");
            detail.Checks.Should().Contain(check => check.CheckId == "accounting-scope-resolved"
                && check.Status == ProviderLedgerReconciliationCheckStatusDto.Matched);
        }
        finally
        {
            DeleteTempRoot(root);
        }
    }

    [Theory]
    [InlineData("brokerage-sync")]
    [InlineData("PlaidCachedBalance")]
    [InlineData("PlaidCurrentDepositV1")]
    public async Task LaterInstitutionBalance_DoesNotReplaceTheIndependentBalanceForTheSameDate(string laterSource)
    {
        var root = CreateTempRoot();
        try
        {
            await using var fixture = await CreateFixtureAsync(root, includeSecurityLookup: true, internalCash: 49_900m);
            if (laterSource == "brokerage-sync")
                await ResyncAsync(fixture);
            else
                await RecordBalanceAsync(fixture, 50_000m, laterSource);

            var detail = await fixture.RunReconciliationAsync(fixture.AccountId);

            detail.Breaks.Should().ContainSingle(row => row.Code == "CASH_BALANCE_MISMATCH")
                .Which.ExpectedAmount.Should().Be(49_900m);
        }
        finally
        {
            DeleteTempRoot(root);
        }
    }

    [Fact]
    public async Task PostedPositionThatCannotBeCompared_BlocksTheRunInsteadOfReportingAMatch()
    {
        var root = CreateTempRoot();
        try
        {
            await using var fixture = await CreateFixtureAsync(root, includeSecurityLookup: true);
            // Cash agrees, but the opening position has no canonical lots, so quantity and cost are unknown.
            var service = CreatePostedLedgerService(fixture, PostedOpening(fixture.AccountId, cash: 50_000m, cost: 15_000m));

            var detail = await service.RunAsync(fixture.AccountId, fixture.QueueScope);

            detail.ShadowBookComparison!.Lines.Should().Contain(line => line.Dimension == "posted-ledger-cash"
                && line.Status == ProviderLedgerReconciliationCheckStatusDto.Matched);
            detail.Summary.Status.Should().Be(ProviderLedgerReconciliationStatusDto.Blocked);
            detail.Outcome!.State.Should().Be(OperationTerminalState.Blocked);
            detail.Breaks.Where(row => row.Code.EndsWith("_UNAVAILABLE", StringComparison.Ordinal))
                .Select(row => row.CheckId).Should().BeEquivalentTo(
                    "shadow-book:posted-ledger-position-quantity:AAPL",
                    "shadow-book:posted-ledger-position-cost-basis:AAPL");
        }
        finally
        {
            DeleteTempRoot(root);
        }
    }

    [Fact]
    public async Task JournalPostedDuringTheComparison_FailsRetryablyInsteadOfSettlingAsBlocked()
    {
        var root = CreateTempRoot();
        try
        {
            await using var fixture = await CreateFixtureAsync(root, includeSecurityLookup: true);
            var opening = PostedOpening(fixture.AccountId, cash: 50_000m, cost: 15_000m);
            var service = CreatePostedLedgerService(fixture, opening, opening with { GlobalSequence = 2 });

            var detail = await service.RunAsync(fixture.AccountId, fixture.QueueScope);

            detail.Outcome!.State.Should().Be(OperationTerminalState.Failed);
        }
        finally
        {
            DeleteTempRoot(root);
        }
    }

    [Fact]
    public async Task OwnershipOutageWhileRetainingCases_IsRetryableEvenWhenEvidenceIsBlocked()
    {
        var root = CreateTempRoot();
        try
        {
            await using var fixture = await CreateFixtureAsync(root, includeSecurityLookup: true,
                recordInternalSnapshot: false, includeBreakQueue: true);
            var registry = fixture.Services.GetRequiredService<IFundProfileTenancyRegistry>();
            var owner = new FundProfileOwnership(fixture.AccountId.ToString("D"), fixture.QueueScope.TenantId, fixture.QueueScope.CompanyId);
            var reads = 0;
            registry.ResolveAsync(Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns(_ => ++reads == 2
                ? Task.FromException<FundProfileOwnership?>(new IOException("Injected ownership outage."))
                : Task.FromResult<FundProfileOwnership?>(owner));
            var request = new ProviderLedgerReconciliationRequestDto(OperationId: "daily-ownership");

            var failed = await fixture.RunReconciliationAsync(fixture.AccountId, request);
            var retried = await fixture.RunReconciliationAsync(fixture.AccountId, request);

            failed.Outcome!.State.Should().Be(OperationTerminalState.Failed);
            retried.Outcome!.State.Should().Be(OperationTerminalState.Blocked);
            (await fixture.Services.GetRequiredService<IReconciliationBreakQueueRepository>().GetAllAsync(fixture.QueueScope))
                .Select(item => item.SourceReference).Should().Contain(retried.Breaks.Select(row => row.BreakKey));
        }
        finally
        {
            DeleteTempRoot(root);
        }
    }

    [Fact]
    public async Task FailureBeforeEvidenceWasRead_RetriesUnderTheSameOperationAndKeepsBreakAging()
    {
        var root = CreateTempRoot();
        try
        {
            await using var fixture = await CreateFixtureAsync(root, includeSecurityLookup: true, internalCash: 49_900m, includeBreakQueue: true);
            var earlier = await fixture.RunReconciliationAsync(fixture.AccountId);
            var accounts = Substitute.For<IFundAccountService>();
            accounts.GetAccountAsync(fixture.AccountId, Arg.Any<CancellationToken>())
                .Returns(_ => fixture.AccountService.GetAccountAsync(fixture.AccountId));
            accounts.GetLatestBalanceSnapshotAsync(fixture.AccountId, Arg.Any<CancellationToken>())
                .Returns(Task.FromException<AccountBalanceSnapshotDto?>(new IOException("Injected outage.")));
            var request = new ProviderLedgerReconciliationRequestDto(OperationId: "daily-retry");
            var failed = await CreateLoggingService(fixture, new RecordingLogger<ProviderLedgerReconciliationService>(), accounts)
                .RunAsync(fixture.AccountId, fixture.QueueScope, request);
            failed.Outcome!.State.Should().Be(OperationTerminalState.Failed);
            (await fixture.Reconciliation.GetLatestAsync(fixture.AccountId))!.Outcome!.State
                .Should().Be(OperationTerminalState.Failed, "readers must see that the newest attempt failed");

            var recovered = await fixture.RunReconciliationAsync(fixture.AccountId, request);

            recovered.Outcome!.State.Should().Be(OperationTerminalState.CompletedWithWarnings);
            recovered.Outcome.AttemptNumber.Should().Be(2);
            CashBreak(recovered).FirstObservedAt.Should().Be(CashBreak(earlier).FirstObservedAt);
        }
        finally
        {
            DeleteTempRoot(root);
        }
    }

    [Theory]
    [InlineData(true, OperationTerminalState.CompletedWithWarnings)]
    [InlineData(false, OperationTerminalState.Blocked)]
    public async Task SyncBetweenFailedAttempts_IsAcceptedOnlyByTheScheduledRetry(bool scheduled, OperationTerminalState expected)
    {
        var root = CreateTempRoot();
        try
        {
            var failNextWrite = true;
            var (repository, cases) = CreateCaseRepository(() =>
            {
                if (failNextWrite)
                {
                    failNextWrite = false;
                    throw new IOException("Injected queue outage.");
                }
            });
            await using var fixture = await CreateFixtureAsync(root, includeSecurityLookup: true, internalCash: 49_900m,
                includeBreakQueue: true, breakQueueRepository: repository);
            var request = new ProviderLedgerReconciliationRequestDto(OperationId: "daily-resync");
            Task<ProviderLedgerReconciliationDetailDto> Run() => scheduled
                ? fixture.Reconciliation.RunScheduledAsync(fixture.AccountId, fixture.QueueScope, request)
                : fixture.RunReconciliationAsync(fixture.AccountId, request);
            (await Run()).Outcome!.State.Should().Be(OperationTerminalState.Failed);
            await ResyncAsync(fixture);

            var retried = await Run();

            retried.Outcome!.State.Should().Be(expected);
            if (scheduled)
            {
                cases.Values.Select(item => item.SourceReference).Should().OnlyHaveUniqueItems()
                    .And.Contain(retried.Breaks.Select(row => row.BreakKey));
                (await Run()).Should().BeEquivalentTo(retried, "a completed result is returned, not recomputed");
            }
            else
            {
                retried.Outcome.Issues.Should().Contain(issue => issue.Code == "OPERATION_ID_INPUT_CONFLICT");
            }
        }
        finally
        {
            DeleteTempRoot(root);
        }
    }

    [Fact]
    public async Task PersistingBreak_GetsACaseForEachAsOfDateAndDoesNotBlockLaterRuns()
    {
        var root = CreateTempRoot();
        try
        {
            await using var fixture = await CreateFixtureAsync(root, includeSecurityLookup: true, internalCash: 49_900m, includeBreakQueue: true);
            var queue = fixture.Services.GetRequiredService<IReconciliationBreakQueueRepository>();
            var first = await fixture.RunReconciliationAsync(fixture.AccountId);
            var firstCases = await queue.GetAllAsync(fixture.QueueScope);
            // A run also seeds review cases that are not breaks, so compare sources rather than counts.
            var sources = firstCases.Select(item => item.SourceReference).ToArray();
            sources.Should().OnlyHaveUniqueItems().And.Contain(first.Breaks.Select(row => row.BreakKey));

            await ResyncAsync(fixture);
            var sameDay = await fixture.RunReconciliationAsync(fixture.AccountId);
            sameDay.Outcome!.State.Should().Be(OperationTerminalState.CompletedWithWarnings);
            (await queue.GetAllAsync(fixture.QueueScope)).Should().HaveCount(firstCases.Count, "the open case already covers the same amount and date");

            var nextDate = DateOnly.FromDateTime(DateTime.UtcNow.Date).AddDays(1);
            await RecordBalanceAsync(fixture, 49_900m, "internal-ledger", nextDate);
            var nextDay = await fixture.RunReconciliationAsync(fixture.AccountId);

            nextDay.Outcome!.State.Should().Be(OperationTerminalState.CompletedWithWarnings);
            var all = await queue.GetAllAsync(fixture.QueueScope);
            // Hard close selects cases by exact as-of date, so each date needs the full set.
            all.Where(item => item.AsOfDate == nextDate).Select(item => item.SourceReference).Should().BeEquivalentTo(sources);
            all.Where(item => item.AsOfDate != nextDate).Should().BeEquivalentTo(firstCases, "earlier casework is never edited");
        }
        finally
        {
            DeleteTempRoot(root);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ChangedAmountOrResolvedCase_OpensANewCaseInsteadOfReusingTheReviewedOne(bool resolveFirst)
    {
        var root = CreateTempRoot();
        try
        {
            var (repository, cases) = CreateCaseRepository();
            await using var fixture = await CreateFixtureAsync(root, includeSecurityLookup: true, internalCash: 49_900m,
                includeBreakQueue: true, breakQueueRepository: repository);
            await fixture.RunReconciliationAsync(fixture.AccountId);
            var reviewed = cases.Values.Single(item => item.Category == ReconciliationBreakCategory.CashMismatch);
            if (resolveFirst)
                cases[reviewed.BreakId] = reviewed with { Status = ReconciliationBreakQueueStatus.Resolved };
            await ResyncAsync(fixture);
            await RecordBalanceAsync(fixture, resolveFirst ? 49_900m : 49_000m, "internal-ledger");

            var rerun = await fixture.RunReconciliationAsync(fixture.AccountId);

            rerun.Outcome!.State.Should().Be(OperationTerminalState.CompletedWithWarnings);
            var cash = cases.Values.Where(item => item.Category == ReconciliationBreakCategory.CashMismatch).ToArray();
            cash.Should().HaveCount(2);
            cash.Single(item => item.BreakId != reviewed.BreakId).Should().Match<ReconciliationBreakQueueItem>(item =>
                item.Status == ReconciliationBreakQueueStatus.Open && item.Variance == (resolveFirst ? 100m : 1_000m));
        }
        finally
        {
            DeleteTempRoot(root);
        }
    }

    [Fact]
    public async Task RefusedNewCase_DoesNotStopTheNewCaseOfAnEarlierChangedBreak()
    {
        var root = CreateTempRoot();
        try
        {
            await using var fixture = await CreateFixtureAsync(root, includeSecurityLookup: true, internalCash: 49_900m, includeBreakQueue: true);
            var queue = fixture.Services.GetRequiredService<IReconciliationBreakQueueRepository>();
            await fixture.RunReconciliationAsync(fixture.AccountId);
            // Hold every other break under an unscoped case. The account cannot see it, so its break looks new but is refused.
            foreach (var other in (await queue.GetAllAsync(fixture.QueueScope)).Where(item => item.Category != ReconciliationBreakCategory.CashMismatch))
            {
                await queue.DeleteAsync(other.BreakId);
                await queue.CreateIfMissingAsync(other with { TenantId = null, CompanyId = null });
            }
            (await queue.GetAllAsync()).Should().Contain(item => item.TenantId == null);
            await ResyncAsync(fixture);
            await RecordBalanceAsync(fixture, 49_000m, "internal-ledger");

            await ((Func<Task>)(() => fixture.RunReconciliationAsync(fixture.AccountId))).Should().NotThrowAsync();

            (await queue.GetAllAsync(fixture.QueueScope)).Where(item => item.Category == ReconciliationBreakCategory.CashMismatch)
                .Select(static item => item.Variance).Should().BeEquivalentTo([100m, 1_000m]);
        }
        finally
        {
            DeleteTempRoot(root);
        }
    }

    [Theory]
    [InlineData("dividend-aapl", false, 1)]
    [InlineData("dividend-aapl", true, 2)]
    [InlineData("dividend-aapl-corrected", false, 2)]
    public async Task CorrectedDividend_GetsItsOwnCaseOnceTheSyncAcceptsIt(string correctedId, bool relink, int expectedCases)
    {
        var root = CreateTempRoot();
        try
        {
            var (repository, cases) = CreateCaseRepository();
            var activity = new DividendActivityAdapter();
            await using var fixture = await CreateFixtureAsync(root, includeSecurityLookup: true, activityAdapter: activity,
                capabilityRouter: new SelectiveCapabilityRouter(ProviderCapabilityKind.CorporateActions),
                includeBreakQueue: true, breakQueueRepository: repository);
            ReconciliationBreakQueueItem[] Dividends() => cases.Values
                .Where(item => item.SourceReference!.StartsWith("dividend-aapl", StringComparison.Ordinal)).ToArray();
            await fixture.RunReconciliationAsync(fixture.AccountId);
            var original = Dividends().Should().ContainSingle().Subject;
            await ResyncAsync(fixture);
            await fixture.RunReconciliationAsync(fixture.AccountId);
            Dividends().Should().ContainSingle("the same dividend needs no second review");

            (activity.TransactionId, activity.Amount) = (correctedId, 200m);
            if (relink)
                (await fixture.BrokerageSync.LinkAccountAsync(fixture.AccountId, new BrokerageAccountLinkRequestDto("alpaca", "PA-LEDGER"))).Should().NotBeNull();
            await ResyncAsync(fixture);
            await fixture.RunReconciliationAsync(fixture.AccountId);
            await ResyncAsync(fixture);
            var rerun = await fixture.RunReconciliationAsync(fixture.AccountId);

            Dividends().Should().HaveCount(expectedCases).And.Contain(original, "an earlier case is never edited");
            // One link refuses changed economics under an accepted ID, so the run says its evidence is stale.
            rerun.Breaks.Any(row => row.Code == "PROVIDER_PROJECTION_STALE").Should().Be(expectedCases == 1);
        }
        finally
        {
            DeleteTempRoot(root);
        }
    }

    [Fact]
    public async Task HoldingCoverageCase_IsReusedWhenOnlyTheMarketValueMoves()
    {
        var root = CreateTempRoot();
        try
        {
            var (repository, cases) = CreateCaseRepository();
            await using var fixture = await CreateFixtureAsync(root, includeSecurityLookup: true,
                capabilityRouter: new SelectiveCapabilityRouter(ProviderCapabilityKind.CorporateActions),
                portfolioAdapter: new RepricingPortfolioAdapter(), includeBreakQueue: true, breakQueueRepository: repository);
            ReconciliationBreakQueueItem[] Coverage() => cases.Values.Where(item => item.SourceType == "provider-corporate-action").ToArray();
            await fixture.RunReconciliationAsync(fixture.AccountId);
            var original = Coverage().Should().ContainSingle().Subject;

            await ResyncAsync(fixture);
            await fixture.RunReconciliationAsync(fixture.AccountId);

            var amount = (await fixture.RunReconciliationAsync(fixture.AccountId)).CorporateActionReadiness!.EvidenceCandidates.Single().Amount;
            amount.Should().Be(18_850m, "the sync did move the market value");
            Coverage().Should().ContainSingle().Which.Should().BeSameAs(original);
        }
        finally
        {
            DeleteTempRoot(root);
        }
    }

    [Fact]
    public async Task BreakWhoseSidesMoveTogether_OpensANewCase()
    {
        var root = CreateTempRoot();
        try
        {
            var (repository, cases) = CreateCaseRepository();
            var portfolio = new RepricingPortfolioAdapter { CashStep = 1_000m };
            await using var fixture = await CreateFixtureAsync(root, includeSecurityLookup: true, internalCash: 49_900m,
                portfolioAdapter: portfolio, includeBreakQueue: true, breakQueueRepository: repository);
            var before = CashBreak(await fixture.RunReconciliationAsync(fixture.AccountId));
            await ResyncAsync(fixture);
            await RecordBalanceAsync(fixture, 50_900m, "internal-ledger");

            var after = CashBreak(await fixture.RunReconciliationAsync(fixture.AccountId));

            after.Variance.Should().Be(before.Variance);
            after.ActualAmount.Should().NotBe(before.ActualAmount);
            cases.Values.Count(item => item.SourceReference == before.BreakKey).Should().Be(2);
        }
        finally
        {
            DeleteTempRoot(root);
        }
    }

    [Fact]
    public async Task DailyTarget_RunsThroughTheRealServiceAndMatchesOwnershipIgnoringCase()
    {
        var root = CreateTempRoot();
        try
        {
            await using var fixture = await CreateFixtureAsync(root, includeSecurityLookup: true, includeBreakQueue: true);

            var state = await ProviderLedgerDailyReconciliationWorker.RunTargetAsync(fixture.Services,
                DailyTarget(fixture) with { CompanyId = fixture.QueueScope.CompanyId.ToUpperInvariant() }, "daily-target", CancellationToken.None);

            state.Should().Be(OperationTerminalState.Succeeded);
            (await fixture.Reconciliation.GetLatestAsync(fixture.AccountId))!.Outcome!.OperationId.Should().Be("daily-target");
        }
        finally
        {
            DeleteTempRoot(root);
        }
    }

    [Fact]
    public async Task DailyTarget_AuthorityOutageIsRetryableRatherThanSettledForTheDay()
    {
        var root = CreateTempRoot();
        try
        {
            await using var fixture = await CreateFixtureAsync(root, includeSecurityLookup: true, includeBreakQueue: true);
            var books = Substitute.For<ILedgerBookService>();
            books.ListBooksAsync(Arg.Any<LedgerBookQuery>(), Arg.Any<CancellationToken>())
                .Returns(Task.FromException<IReadOnlyList<LedgerBookDto>>(new IOException("Injected ledger outage.")));
            using var services = new ServiceCollection()
                .AddSingleton(fixture.Services.GetRequiredService<IFundProfileTenancyRegistry>())
                .AddSingleton(fixture.AccountService)
                .AddSingleton(CreateLoggingService(fixture, new RecordingLogger<ProviderLedgerReconciliationService>(), ledgerBooks: books))
                .BuildServiceProvider();

            var state = await ProviderLedgerDailyReconciliationWorker.RunTargetAsync(services, DailyTarget(fixture), "daily-outage", CancellationToken.None);

            state.Should().Be(OperationTerminalState.Failed);
        }
        finally
        {
            DeleteTempRoot(root);
        }
    }

    private sealed class DividendActivityAdapter : IBrokerageActivitySync
    {
        private readonly DateTimeOffset _postedAt = DateTimeOffset.UtcNow.AddDays(-2);

        public string TransactionId { get; set; } = "dividend-aapl";

        public decimal Amount { get; set; } = 100m;

        public string ProviderId => "alpaca";

        public Task<BrokerageActivitySnapshotDto> GetActivitySnapshotAsync(
            string externalAccountId, DateTimeOffset? since = null, CancellationToken ct = default)
            => Task.FromResult(new BrokerageActivitySnapshotDto("alpaca", externalAccountId, DateTimeOffset.UtcNow, Orders: [], Fills: [],
                CashTransactions: [new BrokerageCashTransactionDto(TransactionId, "DIVIDEND", Amount, "USD",
                    _postedAt, "AAPL", "AAPL dividend")]));
    }

    /// <summary>Reports a higher market value, and optionally more cash, on every sync.</summary>
    private sealed class RepricingPortfolioAdapter : IBrokeragePortfolioSync
    {
        private int _syncs;

        public decimal CashStep { get; init; }

        public string ProviderId => "alpaca";

        public Task<BrokeragePortfolioSnapshotDto> GetPortfolioSnapshotAsync(string externalAccountId, CancellationToken ct = default)
        {
            var step = _syncs++;
            var cash = 50_000m + step * CashStep;
            var marketValue = 18_750m + step * 100m;
            return Task.FromResult(new BrokeragePortfolioSnapshotDto(
                new BrokerageExternalAccountDto("alpaca", externalAccountId, "Provider Ledger Account", "active", "USD", DateTimeOffset.UtcNow),
                new BrokerageBalanceSnapshotDto(cash, cash + marketValue, cash + marketValue, "USD"),
                [new BrokeragePositionSnapshotDto("AAPL", 100m, 150m, marketValue / 100m, marketValue, marketValue - 15_000m,
                    "Equity", "Apple Inc.", "pos-aapl", "USD")],
                DateTimeOffset.UtcNow));
        }
    }

    private static ProviderLedgerDailyReconciliationTarget DailyTarget(TestFixture fixture)
        => new(fixture.QueueScope.TenantId, fixture.QueueScope.CompanyId, fixture.AccountId.ToString("D"), fixture.AccountId);

    private static ProviderLedgerReconciliationBreakDto CashBreak(ProviderLedgerReconciliationDetailDto detail)
        => detail.Breaks.Single(row => row.Code == "CASH_BALANCE_MISMATCH");

    private static Task ResyncAsync(TestFixture fixture)
        => fixture.BrokerageSync.RunSyncAsync(fixture.AccountId, new WorkstationBrokerageSyncRunRequestDto("alpaca", "PA-LEDGER", "tests"));

    private static Task RecordBalanceAsync(TestFixture fixture, decimal cash, string source, DateOnly? asOfDate = null)
        => fixture.AccountService.RecordBalanceSnapshotAsync(new RecordAccountBalanceSnapshotRequest(
            fixture.AccountId, asOfDate ?? DateOnly.FromDateTime(DateTime.UtcNow.Date), "USD", cash, source, RecordedBy: "tests",
            SecuritiesMarketValue: 18_750m, AccruedInterest: 0m, PendingSettlement: 0m, UnrealizedPnl: 3_750m));

    private static (IReconciliationBreakQueueRepository Repository, Dictionary<string, ReconciliationBreakQueueItem> Cases)
        CreateCaseRepository(Action? beforeCreate = null)
    {
        var cases = new Dictionary<string, ReconciliationBreakQueueItem>(StringComparer.Ordinal);
        var repository = Substitute.For<IReconciliationBreakQueueRepository>();
        repository.GetByIdAsync(Arg.Any<ReconciliationBreakQueueScope>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(call => Task.FromResult(cases.GetValueOrDefault(call.ArgAt<string>(1))));
        repository.GetAllAsync(Arg.Any<ReconciliationBreakQueueScope>(), Arg.Any<ReconciliationBreakQueueStatus?>(), Arg.Any<CancellationToken>())
            .Returns(_ => Task.FromResult<IReadOnlyList<ReconciliationBreakQueueItem>>(cases.Values.ToArray()));
        repository.CreateIfMissingAsync(Arg.Any<ReconciliationBreakQueueScope>(), Arg.Any<ReconciliationBreakQueueItem>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                beforeCreate?.Invoke();
                var item = call.ArgAt<ReconciliationBreakQueueItem>(1);
                return Task.FromResult(cases.TryAdd(item.BreakId, item));
            });
        return (repository, cases);
    }

    private static ProviderLedgerReconciliationService CreatePostedLedgerService(TestFixture fixture, LedgerJournalEntryRecord posted, LedgerJournalEntryRecord? postedOnReread = null)
    {
        var store = Substitute.For<ILedgerJournalStore>();
        store.QueryAsync(Arg.Any<LedgerJournalEntryQuery>(), Arg.Any<CancellationToken>()).Returns([posted], [postedOnReread ?? posted]);
        store.ListOpenTaxLotsAsync(Arg.Any<Guid>(), Arg.Any<LedgerAccount>(), Arg.Any<CancellationToken>())
            .Returns(Array.Empty<LedgerTaxLotRecord>());
        return new(fixture.BrokerageSync, fixture.AccountService,
            fixture.Services.GetRequiredService<BrokeragePortfolioSyncOptions>(),
            fixture.Services.GetRequiredService<ILogger<ProviderLedgerReconciliationService>>(),
            securityReferenceLookup: fixture.Services.GetService<ISecurityReferenceLookup>(),
            ledgerBookService: fixture.Services.GetRequiredService<ILedgerBookService>(),
            fundProfileTenancyRegistry: fixture.Services.GetRequiredService<IFundProfileTenancyRegistry>(),
            postedJournalStore: store);
    }

    private static LedgerJournalEntryRecord PostedOpening(Guid accountId, decimal cash, decimal cost)
    {
        var id = Guid.NewGuid();
        var at = DateTimeOffset.UtcNow.AddDays(-1);
        var account = accountId.ToString("D");
        LedgerEntry Line(LedgerAccount ledgerAccount, decimal debit, decimal credit)
            => new(Guid.NewGuid(), id, at, ledgerAccount, debit, credit, "Opening balance");
        return new(new JournalEntry(id, at, "Opening balance",
            [
                Line(LedgerAccounts.CashFor(account), cash, 0m),
                Line(LedgerAccounts.Securities(LedgerSecurityKey.Unresolved("AAPL"), account), cost, 0m),
                Line(LedgerAccounts.CapitalAccountFor(account), 0m, cash + cost)
            ], new JournalEntryMetadata()), accountId, Guid.NewGuid(), null, null, 1, at);
    }
}
