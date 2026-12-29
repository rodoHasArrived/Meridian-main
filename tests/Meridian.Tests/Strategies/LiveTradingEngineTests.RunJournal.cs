using FluentAssertions;
using Meridian.Backtesting.Sdk;
using Meridian.Execution.Adapters;
using Meridian.Execution.Live;
using Meridian.Execution.Services;
using Meridian.Ledger;
using Meridian.Storage.Archival;
using Meridian.Storage.Ledger;
using Meridian.Storage.Operations;
using Meridian.Strategies.Live;
using Meridian.Strategies.Models;
using Meridian.Strategies.Storage;

namespace Meridian.Tests.Strategies;

public sealed partial class LiveTradingEngineTests
{
    [Fact]
    public async Task PaperRun_JournalsFillsAcrossARestart_AndArchivesTheWholeJournal()
    {
        const int ordersPerActivation = 2;
        var root = Path.Combine(Path.GetTempPath(), "meridian-run-journal", Guid.NewGuid().ToString("N"));
        try
        {
            StrategyRunStore OpenStore() => new(new FileOperationalCaseHistoryStore(Path.Combine(root, "runs")),
                new JsonlStrategyRunLedgerArchive(root, new AtomicFileWriterAdapter()));
            var journals = new FileLedgerJournalLogFactory(Path.Combine(root, "journals"));
            var catalog = new LiveStrategyCatalog().Register(BurstOrderLiveStrategy.CatalogId,
                context => new BurstOrderLiveStrategy(context.StrategyId, ordersPerActivation));
            var run = CreatePaperRun(BurstOrderLiveStrategy.CatalogId,
                new Dictionary<string, string> { ["symbols"] = "AAPL" });
            await OpenStore().RecordRunAsync(run);
            // Survives the restart, as a restored paper book does; without it the run could not continue.
            var portfolio = new PaperTradingPortfolio(100_000m);

            await ActivateAsync(async (engine, _) => (await engine.TryLaunchAsync(run)).Launched.Should().BeTrue(), price: 40m);
            (await journals.LoadAsync(run.RunId))!.Journal.Should().HaveCount(1 + ordersPerActivation,
                "the opening capital and every fill must already be on disk when the host goes down");

            await ActivateAsync(async (engine, store) =>
            {
                (await engine.ResumePendingRunsAsync()).Should().Be(1);
                await WaitForLifecycleAsync(store, run.RunId, StrategyRunLifecycleEventType.Recovered);
            }, price: 50m, stop: true);

            var completed = (await OpenStore().GetRunByIdAsync(run.RunId))!;
            completed.LastLifecycleEvent.Should().Be(StrategyRunLifecycleEventType.Completed);
            completed.Metrics!.EngineMetadata!.CoverageWarnings.Should().Contain(warning => warning.Contains("continues across activations"));
            var archived = completed.Metrics.Ledger;
            archived.Journal.Should().HaveCount(1 + 2 * ordersPerActivation, "the capital is posted once, not once per activation");
            var spent = ordersPerActivation * (40m + 50m);
            archived.GetBalance(LedgerAccounts.CashAccount(BacktestDefaults.DefaultBrokerageAccountId)).Should().Be(100_000m - spent);
            var verification = await journals.VerifyAsync(run.RunId);
            verification!.IsIntact.Should().BeTrue(verification.Reason);
            verification.EntryCount.Should().Be(archived.Journal.Count);

            async Task ActivateAsync(Func<LiveTradingEngine, StrategyRunStore, Task> start, decimal price, bool stop = false)
            {
                var store = OpenStore();
                var hub = new LiveMarketEventHub();
                var cache = new LiveMarketDataCache();
                var orders = new RecordingOrderManager(price);
                await using var engine = CreateEngine(store, hub, cache, orders, catalog, portfolio: portfolio, ledgerJournals: journals);
                await start(engine, store);
                await PublishTradesUntilAsync(hub, cache, "AAPL", price, () => orders.Requests.Count == ordersPerActivation);
                ApplyFills(portfolio, orders, price);
                if (stop)
                    (await engine.StopRunAsync(run.RunId)).Should().BeTrue();
            }
        }
        finally
        {
            if (Directory.Exists(root))
                Directory.Delete(root, recursive: true);
        }
    }
}
