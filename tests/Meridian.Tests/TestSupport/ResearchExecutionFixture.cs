using System.Globalization;
using System.Text;
using Meridian.Backtesting.Sdk;
using Meridian.Backtesting.Sdk.Strategies.Composed;
using Meridian.Backtesting.StrategyBuilder;
using Meridian.Contracts.Domain.Models;
using Meridian.Contracts.Integrity;
using Meridian.Storage;
using Meridian.Storage.Backfill;
using Meridian.Storage.Lifecycle;
using Meridian.Strategies.Artifacts;
using Meridian.Strategies.Live.Strategies;
using Meridian.Strategies.Models;
using Meridian.Strategies.Promotions;
using ExecutionSdk = Meridian.Execution.Sdk;

namespace Meridian.Tests.TestSupport;

/// <summary>
/// An offline research and execution scenario. The executable, paper run and expired grant are
/// deliberately unrelated to the Builder definition. Similar labels must not connect them.
/// </summary>
internal static class ResearchExecutionFixture
{
    internal const string Actor = "fixture-researcher";
    internal const string Name = "Weekly dips";
    internal const string Symbol = "DIP";
    internal const string Benchmark = "INDEX";
    internal const string ChangedSource = "second-feed";
    internal static readonly ResearchScope Owner = new("tenant-fixture", "fund-one");
    internal static readonly ResearchScope Peer = new("tenant-fixture", "fund-two");
    internal static readonly DateOnly From = new(2021, 3, 1);
    internal static readonly DateOnly To = new(2021, 3, 19);
    internal static readonly DateTimeOffset AsOf = new(2021, 4, 2, 12, 0, 0, TimeSpan.Zero);
    internal static readonly Guid Account = Guid.Parse("1a5ba5c5-f715-4408-99be-0b7b08be3a48");
    internal static readonly Guid FixtureSecurityId = Guid.Parse("e0ad6fc0-ff02-4a93-88dd-d6f37c0c35b9");
    internal static readonly Guid Submission = Guid.Parse("0d041c7f-391d-4de6-b1fa-f9b5a9dfa3a0");

    internal static StrategyDefinition Definition(double threshold = 95) => new()
    {
        Name = Name,
        Instruments = [new() { Alias = "X", Symbol = Symbol }],
        Parameters = new Dictionary<string, double> { ["threshold"] = threshold },
        Rules =
        [
            new()
            {
                Name = "dip", Entry = "X.close < threshold", Notional = "0.5 * portfolio_value",
                Legs = [new() { Instrument = "X", Side = TradeLegSide.Buy }],
                Exits = [new() { Reason = "time", When = "holding_days >= 2" }]
            }
        ]
    };

    internal static async Task<StrategyBuilderSavedDefinition> SaveAsync(StrategyDefinitionStore store, ResearchScope scope,
        CancellationToken ct, StrategyBuilderSavedDefinition? previous = null, double threshold = 95)
    {
        var (status, saved) = await store.SaveAsync(scope.TenantId, scope.CompanyId, Actor, Definition(threshold),
            "weekly-dips", previous?.Revision, ct);
        return status == StrategyDefinitionSaveStatus.Saved && saved is not null
            ? saved : throw new InvalidOperationException("The fixture definition could not be saved.");
    }

    internal static StrategyBuilderBacktestRequest Historical(string? workingSetId = null) =>
        new(null, From, To, InitialCash: 10_000m, CommissionMinimum: 1m,
            CorporateActions: StrategyBuilderCorporateActionSource.CashEventsOnly, WorkingSetId: workingSetId);

    internal static StrategyBuilderWalkForwardRequest Study() =>
        new(Historical() with { Definition = Definition(), To = To.AddDays(2) }, [new("threshold", [70, 95])],
            TrainingDays: 7, TestDays: 7);

    internal static ResearchExperimentCreate Configuration(StrategyBuilderSavedDefinition saved, string? workingSetId = null) =>
        new(1, saved.DefinitionId, saved.Revision, Historical(workingSetId));

    internal static ResearchExperimentCreate Branch(ResearchExperiment parent) =>
        new(parent.ProjectRevision, parent.DefinitionId, parent.DefinitionRevision, parent.Assumptions, parent.ExperimentId,
            new Dictionary<string, double> { ["threshold"] = 70 });

    internal static Task<ResearchWorkingSetManifest> SealAsync(string root, CancellationToken ct, bool withBenchmark = false) =>
        new FileResearchWorkingSetStore(new StorageOptions { RootPath = root })
            .SealAsync(new ResearchWorkingSetRequest(Name, withBenchmark ? [Symbol, Benchmark] : [Symbol], From, To), Actor, ct);

    internal static async Task<string[]> DailyPartitionsAsync(string root, CancellationToken ct, string symbol = Symbol)
    {
        var imported = await ImportAsync(root, ct, symbol);
        var lines = await File.ReadAllLinesAsync(imported, ct);
        File.Delete(imported);
        var paths = new string[lines.Length];
        for (var day = 0; day < lines.Length; day++)
        {
            var date = From.AddDays(day / 5 * 7 + day % 5);
            paths[day] = Path.Combine(Path.GetDirectoryName(imported)!, date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) + ".jsonl");
            await File.WriteAllTextAsync(paths[day], lines[day] + "\n", ct);
        }
        return paths;
    }

    /// <summary>Three complete trading weeks with a fixed dip on Monday and distinct exits.</summary>
    internal static async Task<string> ImportAsync(string root, CancellationToken ct, string symbol = Symbol,
        string source = "first-feed", bool flat = false, int volume = 1_000_000)
    {
        var csv = new StringBuilder("Date,Open,High,Low,Close,Volume\n");
        for (var day = 0; day < 15; day++)
        {
            var date = From.AddDays(day / 5 * 7 + day % 5);
            var price = flat ? 105 : symbol == Benchmark ? 120 + day : day % 5 == 0 ? 80 : 100 + day / 5;
            csv.Append(CultureInfo.InvariantCulture, $"{date:yyyy-MM-dd},{price},{price},{price},{price},{volume}\n");
        }
        var path = Path.Combine(root, symbol + ".csv");
        await File.WriteAllTextAsync(path, csv.ToString(), ct);
        return (await CsvHistoricalBarImporter.ImportAsync(path, root, symbol, source, HistoricalPriceBasis.Raw, ct)).Path;
    }

    internal static StrategyArtifact ResearchOnly(StrategyBuilderSavedDefinition saved, ResearchScope scope) =>
        StrategyArtifact.FromComposedResearch(scope.TenantId, scope.CompanyId, saved.DefinitionId, saved.Definition);

    internal static StrategyArtifact Executable()
    {
        var strategy = new BuyAndHoldLiveStrategy();
        return StrategyArtifact.FromCode(strategy.StrategyId, strategy,
            new Dictionary<string, string> { ["symbols"] = Symbol, ["quantity"] = "10" },
            new BacktestRequest(From, To, Symbols: [Symbol]));
    }

    internal static StrategyPromotionRecord MissingPromotionEvidence() =>
        new("fixture-promotion", BuyAndHoldLiveStrategy.CatalogId, Name, RunType.Backtest, RunType.Paper,
            "fixture-backtest", null, 0, 0, 0, "Rejected", AsOf, ApprovalReason: "Required evidence is absent.",
            AuditReference: "fixture-rejection", ApprovedBy: Actor);

    internal static StrategyRunEntry DeferredActivation() =>
        new("fixture-paper", BuyAndHoldLiveStrategy.CatalogId, Name, RunType.Paper, AsOf, null, null,
            LastLifecycleEvent: StrategyRunLifecycleEventType.ActivationDeferred, LifecycleEventAtUtc: AsOf,
            ActorId: Actor, Reason: "No matching activation evidence.");

    internal static ExecutionSdk.OrderState PartiallyFilledOrder() => new()
    {
        OrderId = "fixture-order",
        Symbol = Symbol,
        Side = ExecutionSdk.OrderSide.Buy,
        Type = ExecutionSdk.OrderType.Market,
        Quantity = 10m,
        FilledQuantity = 4m,
        AverageFillPrice = 99m,
        Status = ExecutionSdk.OrderStatus.PartiallyFilled,
        CreatedAt = AsOf.AddMinutes(-1),
        LastUpdatedAt = AsOf,
        FundAccountId = Account
    };

    internal static StrategyLiveAuthorization ExpiredAuthorization() =>
        new(Account, "synthetic", Sha256Digest.ComputeUtf8("fixture-only"), [Symbol], 1_000m, "USD", AsOf.AddMinutes(-1));
}
