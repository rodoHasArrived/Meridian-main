using System.IO.Compression;
using System.Text.Json;
using FluentAssertions;
using Meridian.Application.Composition;
using Meridian.Application.SecurityMaster.Validation;
using Meridian.Application.Setup;
using Meridian.Backtesting;
using Meridian.Backtesting.Engine;
using Meridian.Backtesting.Sdk.Strategies.Composed;
using Meridian.Backtesting.StrategyBuilder;
using Meridian.Contracts.Domain.Models;
using Meridian.Contracts.SecurityMaster;
using Meridian.Contracts.Services;
using Meridian.Contracts.Workstation;
using Meridian.Core.Config;
using Meridian.Core.Serialization;
using Meridian.Domain.Events;
using Meridian.Infrastructure.Adapters.Core;
using Meridian.Storage;
using Meridian.Storage.Policies;
using Meridian.Storage.Services;
using Meridian.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;
using ConfigStore = Meridian.Application.UI.ConfigStore;

namespace Meridian.Tests.Ui;

/// <summary>
/// Research readiness follows what a backtest needs: stored bars, and instruments the Security
/// Master validation gate accepts. A saved market data source is never presented as the running one.
/// </summary>
public sealed class SetupPriceHistoryTests
{
    [Fact]
    public async Task ResearchReadiness_AgreesWithTheBacktestService_AtEveryStage()
    {
        using var artifacts = TestArtifactDirectory.Create(nameof(ResearchReadiness_AgreesWithTheBacktestService_AtEveryStage));
        var root = artifacts.RootPath;
        var gate = new FakeGate();
        var service = await CreateServiceAsync(root, gate: gate);
        var backtests = new StrategyBuilderBacktestService(
            _ => new BacktestEngine(
                NullLogger<BacktestEngine>.Instance,
                new StorageCatalogService(root, new StorageOptions()),
                (ISecurityMasterQueryService?)null,
                backtestPreflightService: new BacktestPreflightService(gate)),
            root);
        var request = new StrategyBuilderBacktestRequest(
            StrategyDefinitionExamples.MeanReversionDip(), StoredBars.First, StoredBars.First.AddDays(60),
            CorporateActions: StrategyBuilderCorporateActionSource.CashEventsOnly);

        // Database configured, nothing stored: the next step is to load history, not to map instruments.
        var empty = await service.EvaluateSelectionAsync("custom", ["historical-research"]);
        Research(empty).Status.Should().Be(SetupCapabilityStatus.ConfigurationIncomplete);
        Research(empty).FirstUseRoute.Should().BeNull("a backtest would be refused");
        empty.Plan.Select(step => step.PrerequisiteId).Should().Contain("price-history").And.NotContain("instrument-identity");
        (await backtests.RunAsync(request)).Error.Should().NotBeNull();

        // Bars stored, instrument unknown to Security Master.
        await StoredBars.WriteAsync(root, "SPY", "synthetic", 40);
        var unmapped = await service.EvaluateSelectionAsync("custom", ["historical-research"]);
        Research(unmapped).Status.Should().Be(SetupCapabilityStatus.ConfigurationIncomplete);
        var step = unmapped.Plan.Single(item => item.PrerequisiteId == "instrument-identity");
        step.Detail.Should().Contain("SPY");
        step.Remediation!.Route.Should().Be("/data/security-master");
        (await backtests.RunAsync(request)).Error.Should().Contain("Security Master validation blocked");

        // Instrument accepted: both agree a backtest can run.
        gate.Accepted.Add("SPY");
        var ready = await service.EvaluateSelectionAsync("custom", ["historical-research"]);
        var ran = await backtests.RunAsync(request);

        Research(ready).Status.Should().Be(SetupCapabilityStatus.Ready);
        Research(ready).FirstUseRoute.Should().Be("/strategy/builder");
        Research(ready).UsesSyntheticData.Should().BeTrue("the only stored bars were generated");
        Research(ready).Limitations.Should().Contain(item => item.Contains("synthetic demonstration prices", StringComparison.Ordinal));
        ran.Error.Should().BeNull();
        ran.Summary.Should().NotBeNull();
        gate.PersistedSnapshots.Should().Be(0, "a readiness read records nothing");
    }

    [Fact]
    public async Task ObservedBars_MakeResearchReady_WhateverTheUntestedLiveSource()
    {
        using var artifacts = TestArtifactDirectory.Create(nameof(ObservedBars_MakeResearchReady_WhateverTheUntestedLiveSource));
        await StoredBars.WriteAsync(artifacts.RootPath, "AAPL", "stooq");
        var service = await CreateServiceAsync(artifacts.RootPath, DataSourceKind.Alpaca, new FakeGate("AAPL"));

        var plan = await service.EvaluateSelectionAsync("strategy-research", null);

        Research(plan).Status.Should().Be(SetupCapabilityStatus.Ready, "a backtest reads stored bars, not the live source");
        Research(plan).UsesSyntheticData.Should().BeFalse();
        Prerequisite(plan, "price-history").Detail.Should().Contain("1 instrument (AAPL)").And.Contain("stooq");
        plan.Capabilities.Single(item => item.Id == "market-data-collection").Status
            .Should().Be(SetupCapabilityStatus.AvailableUnverified);
    }

    [Fact]
    public async Task WithoutTheDatabase_TheMissingConnectionIsTheOneIdentityStep()
    {
        using var artifacts = TestArtifactDirectory.Create(nameof(WithoutTheDatabase_TheMissingConnectionIsTheOneIdentityStep));
        await StoredBars.WriteAsync(artifacts.RootPath, "SPY", "stooq");
        var service = await CreateServiceAsync(artifacts.RootPath, gate: new FakeGate("SPY"), securityMasterConfigured: false);

        var plan = await service.EvaluateSelectionAsync("custom", ["historical-research"]);

        plan.Plan.Select(step => step.PrerequisiteId).Should().Contain("persistence-security-master").And.NotContain("instrument-identity");
        Research(plan).Status.Should().NotBe(SetupCapabilityStatus.Ready);
    }

    [Fact]
    public async Task GateThatFailsOrHangs_LeavesResearchUnverified_NeverReady()
    {
        using var artifacts = TestArtifactDirectory.Create(nameof(GateThatFailsOrHangs_LeavesResearchUnverified_NeverReady));
        await StoredBars.WriteAsync(artifacts.RootPath, "SPY", "stooq");

        foreach (var gate in new[] { new FakeGate { Failure = new TimeoutException("Password=synthetic-secret") }, new FakeGate { Hangs = true } })
        {
            var service = await CreateServiceAsync(artifacts.RootPath, gate: gate, timeout: TimeSpan.FromMilliseconds(300));
            var plan = await service.EvaluateSelectionAsync("custom", ["historical-research"]).WaitAsync(TimeSpan.FromSeconds(20));

            Research(plan).Status.Should().Be(SetupCapabilityStatus.Unverified);
            Prerequisite(plan, "instrument-identity").Detail.Should().NotContain("synthetic-secret");
        }
    }

    [Fact]
    public async Task DeletedHistory_IsReportedAsARegression()
    {
        using var artifacts = TestArtifactDirectory.Create(nameof(DeletedHistory_IsReportedAsARegression));
        await StoredBars.WriteAsync(artifacts.RootPath, "SPY", "stooq");
        var service = await CreateServiceAsync(artifacts.RootPath, gate: new FakeGate("SPY"));
        Research(await service.RecheckAsync("operator")).Status.Should().Be(SetupCapabilityStatus.Ready);

        Directory.Delete(Path.Combine(artifacts.RootPath, "SPY"), recursive: true);

        Research(await service.GetAsync("operator")).HasRegressed.Should().BeTrue();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ScheduledBackfillBars_AreCounted_AndABacktestReadsThem(bool retiredForm)
    {
        using var artifacts = TestArtifactDirectory.Create(nameof(ScheduledBackfillBars_AreCounted_AndABacktestReadsThem) + retiredForm);
        var root = artifacts.RootPath;
        await StoredBars.WriteScheduledBackfillAsync(root, "SPY");
        if (retiredForm)
        {
            // Earlier versions stored the bare bar.
            var bar = new HistoricalBar("SPY", StoredBars.First, 100m, 101m, 99m, 100m, 1_000_000, "stooq", 1);
            await File.WriteAllTextAsync(
                Directory.EnumerateFiles(root, "bar_daily_*.jsonl", SearchOption.AllDirectories).Single(),
                JsonSerializer.Serialize(bar, MarketDataJsonContext.Default.HistoricalBar) + "\n");
        }

        var history = SetupPriceHistoryInspector.Inspect(root);

        history.State.Should().Be(SetupPriceHistoryState.DailyBarsStored);
        history.ExampleSymbols.Should().Equal("SPY");
        history.BarSources.Should().Equal("stooq");
        history.UnreplayableSymbols.Should().BeEmpty();
        (await RunAsync(root)).Error.Should().BeNull("setup counts only what a backtest can read");
    }

    [Fact]
    public async Task WeeklyScheduledBars_AreNotDailyHistory_AndABacktestFindsNone()
    {
        using var artifacts = TestArtifactDirectory.Create(nameof(WeeklyScheduledBars_AreNotDailyHistory_AndABacktestFindsNone));
        var root = artifacts.RootPath;
        await StoredBars.WriteScheduledBackfillAsync(root, "SPY", DataGranularity.Weekly);

        SetupPriceHistoryInspector.Inspect(root).State.Should().Be(SetupPriceHistoryState.OtherMarketDataOnly);
        (await RunAsync(root)).Error.Should().StartWith("No stored daily bars for SPY");
    }

    [Fact]
    public async Task ScheduledBackfill_DoesNotAffectInstrumentsReadFromTheSharedRoot()
    {
        using var artifacts = TestArtifactDirectory.Create(nameof(ScheduledBackfill_DoesNotAffectInstrumentsReadFromTheSharedRoot));
        var root = artifacts.RootPath;
        await StoreByPolicyAsync(root, FileNamingConvention.ByDate, CompressionCodec.Gzip, count: 5);
        await StoredBars.WriteScheduledBackfillAsync(root, "AAPL");

        SetupPriceHistoryInspector.Inspect(root).ExampleSymbols.Should().Equal("AAPL", "SPY");
        (await RunAsync(root)).Error.Should().BeNull();
    }

    [Fact]
    public async Task BarsOutsideAnInstrumentsOwnFolder_AreNamedAsNotReadable()
    {
        using var artifacts = TestArtifactDirectory.Create(nameof(BarsOutsideAnInstrumentsOwnFolder_AreNamedAsNotReadable));
        var root = artifacts.RootPath;
        await StoreByPolicyAsync(root, FileNamingConvention.ByDate, CompressionCodec.Gzip, count: 5);
        await StoredBars.WriteScheduledBackfillAsync(root, "SPY", DataGranularity.Weekly);

        var history = SetupPriceHistoryInspector.Inspect(root);

        history.State.Should().Be(SetupPriceHistoryState.OtherMarketDataOnly);
        history.UnreplayableSymbols.Should().Equal("SPY");
        (await RunAsync(root)).Error.Should().StartWith("No stored daily bars for SPY", "the engine reads only the SPY folder once it exists");
    }

    /// <summary>
    /// The policy the storage sink uses decides where workstation backfills land. Setup and the
    /// engine must both find the bars whichever convention is configured.
    /// </summary>
    [Theory]
    [InlineData(FileNamingConvention.BySymbol)]
    [InlineData(FileNamingConvention.ByDate)]
    [InlineData(FileNamingConvention.ByType)]
    [InlineData(FileNamingConvention.BySource)]
    [InlineData(FileNamingConvention.ByAssetClass)]
    [InlineData(FileNamingConvention.Hierarchical)]
    [InlineData(FileNamingConvention.Canonical)]
    [InlineData(FileNamingConvention.Flat)]
    public async Task EveryStorageLayout_IsRecognised_AndItsOriginRead(FileNamingConvention convention)
    {
        using var artifacts = TestArtifactDirectory.Create(nameof(EveryStorageLayout_IsRecognised_AndItsOriginRead) + convention);
        await StoreByPolicyAsync(artifacts.RootPath, convention, CompressionCodec.Gzip, count: 30);

        var history = SetupPriceHistoryInspector.Inspect(artifacts.RootPath);

        history.State.Should().Be(SetupPriceHistoryState.DailyBarsStored);
        history.ExampleSymbols.Should().Equal("SPY");
        history.BarSources.Should().Equal("synthetic");
    }

    private static async Task StoreByPolicyAsync(string root, FileNamingConvention convention, CompressionCodec codec, int count)
    {
        var policy = new JsonlStoragePolicy(new StorageOptions
        {
            RootPath = root,
            NamingConvention = convention,
            DatePartition = DatePartition.Monthly,
            Compress = true,
            CompressionCodec = codec
        });
        var events = Enumerable.Range(0, count * 2)
            .Select(StoredBars.First.AddDays)
            .Where(date => date.DayOfWeek is not (DayOfWeek.Saturday or DayOfWeek.Sunday))
            .Take(count)
            .Select((date, index) => new HistoricalBar("SPY", date, 100m + index, 101m + index, 99m + index, 100m + index, 1_000_000, "synthetic", index + 1))
            .Select(bar => MarketEvent.HistoricalBar(bar.ToTimestampUtc(), bar.Symbol, bar, bar.Source, bar.SequenceNumber));
        foreach (var file in events.GroupBy(policy.GetPath))
        {
            Directory.CreateDirectory(Path.GetDirectoryName(file.Key)!);
            await using var writer = new StreamWriter(new GZipStream(File.Create(file.Key), CompressionLevel.Fastest));
            foreach (var stored in file)
                await writer.WriteLineAsync(JsonSerializer.Serialize(stored, MarketDataJsonContext.HighPerformanceOptions));
        }
    }

    private static Task<StrategyBuilderBacktestResponse> RunAsync(string root) =>
        new StrategyBuilderBacktestService(
                _ => new BacktestEngine(NullLogger<BacktestEngine>.Instance, new StorageCatalogService(root, new StorageOptions())), root)
            .RunAsync(new StrategyBuilderBacktestRequest(
                StrategyDefinitionExamples.MeanReversionDip(), StoredBars.First, StoredBars.First.AddDays(10),
                CorporateActions: StrategyBuilderCorporateActionSource.CashEventsOnly));

    [Fact]
    public void DatabaseSteps_WarnBeforeTheRestart_ThatANewDatabaseNeedsActivation()
    {
        var evidence = new SetupAssistantEvidence(
            new SetupEnvironmentDto("test", "linux", ".NET", "/tmp/appsettings.json", true, "/tmp/data", true, 10_000_000_000, "none", "synthetic", false, []),
            null, null, [], null, "synthetic", null);
        var plan = SetupAssistantPlanner.Build(evidence, SetupAssistantProgress.Empty, DateTimeOffset.UnixEpoch);

        plan.Prerequisites.Where(item => item.Id.StartsWith("persistence-", StringComparison.Ordinal))
            .Should().OnlyContain(item => item.Remediation!.Summary.Contains("terms capability floor", StringComparison.Ordinal));
        Prerequisite(plan, "persistence-security-master").Remediation!.DocumentationPath
            .Should().Be(SetupAssistantPlanner.SecurityMasterActivationDocumentation);
    }

    [Theory]
    [InlineData("SPY/Trade/2026-01-05.jsonl", SetupPriceHistoryState.OtherMarketDataOnly)]
    [InlineData("SPY/HistoricalBar/2026-01-05.jsonl.gz.sha256", SetupPriceHistoryState.Empty)]
    [InlineData("_wal/SPY/HistoricalBar/2026-01-05.jsonl", SetupPriceHistoryState.Empty)]
    [InlineData("workspaces/operator/activity.jsonl", SetupPriceHistoryState.Empty)]
    [InlineData("governance/audit_log.jsonl", SetupPriceHistoryState.Empty)]
    public void FilesThatAreNotBars_AreMarketDataOnlyWhenTheirPathNamesAnEventType(string relativePath, SetupPriceHistoryState expected)
    {
        using var artifacts = TestArtifactDirectory.Create(nameof(FilesThatAreNotBars_AreMarketDataOnlyWhenTheirPathNamesAnEventType));
        var path = Path.Combine(artifacts.RootPath, relativePath);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, "{}\n");

        SetupPriceHistoryInspector.Inspect(artifacts.RootPath).State.Should().Be(expected);
    }

    [Fact]
    public async Task InspectionThatStopsAtItsLimit_NeverReportsAnEmptyStore()
    {
        using var artifacts = TestArtifactDirectory.Create(nameof(InspectionThatStopsAtItsLimit_NeverReportsAnEmptyStore));
        await StoredBars.WriteAsync(artifacts.RootPath, "ZZZ", "stooq");

        SetupPriceHistoryInspector.Inspect(artifacts.RootPath, entryLimit: 0).State
            .Should().Be(SetupPriceHistoryState.Unknown);
    }

    [Fact]
    public async Task UnreadableBar_CountsAsStored_ButItsOriginIsNotClaimed()
    {
        using var artifacts = TestArtifactDirectory.Create(nameof(UnreadableBar_CountsAsStored_ButItsOriginIsNotClaimed));
        var directory = Directory.CreateDirectory(Path.Combine(artifacts.RootPath, "SPY", "HistoricalBar"));
        await File.WriteAllTextAsync(Path.Combine(directory.FullName, "bars_csv_2026-01-05.jsonl"), "not json\n");
        var service = await CreateServiceAsync(artifacts.RootPath);

        var plan = await service.EvaluateSelectionAsync("custom", ["historical-research"]);

        Prerequisite(plan, "price-history").Status.Should().Be(SetupPrerequisiteStatus.Satisfied);
        Prerequisite(plan, "price-history").Detail.Should().Contain("was not determined");
        Research(plan).UsesSyntheticData.Should().BeFalse();
    }

    // ── Remediation offers only what the running host can load ───────────────────────────

    [Fact]
    public void OnlyGeneratedPricesAvailable_LinksToAFilledInBackfillForm_AndSaysTheyAreNotReal()
    {
        var remediation = HistoryRemediation(new SetupHistoricalSourceEvidence("synthetic", "Synthetic Historical Provider", true));

        remediation.Route.Should().Be("/data/backfills?load=history&provider=synthetic&symbols=SPY");
        remediation.ActionLabel.Should().Be("Load generated prices");
        remediation.Summary.Should().Contain("never real prices");
        remediation.RequiresHostRestart.Should().BeFalse();
    }

    [Fact]
    public void RealSourceAvailable_LeavesTheChoiceToTheOperator()
    {
        var remediation = HistoryRemediation(
            new SetupHistoricalSourceEvidence("synthetic", "Synthetic Historical Provider", true),
            new SetupHistoricalSourceEvidence("stooq", "Stooq", false));

        remediation.Route.Should().Be("/data/backfills?load=history");
        remediation.Summary.Should().Contain("Stooq").And.Contain("generates demonstration prices");
    }

    [Fact]
    public void NoHistoricalSource_NamesTheSettingInsteadOfAFormThatCannotRun()
    {
        var remediation = HistoryRemediation();

        remediation.Route.Should().Be("/settings/providers");
        remediation.ConfigurationKeys.Should().Equal("Backfill:Providers:Synthetic:Enabled");
        remediation.Summary.Should().Contain("turn on generated prices in the Setup Assistant");
        remediation.RequiresHostRestart.Should().BeFalse("the switch applies to the next load");
    }

    // ── Saved and running market data source ─────────────────────────────────────────────

    [Fact]
    public async Task SavedSourceChange_StaysUnverifiedUntilTheHostRestarts_AndRevertingClearsIt()
    {
        using var artifacts = TestArtifactDirectory.Create(nameof(SavedSourceChange_StaysUnverifiedUntilTheHostRestarts_AndRevertingClearsIt));
        var service = await CreateServiceAsync(artifacts.RootPath, DataSourceKind.Alpaca);
        var store = new ConfigStore(Path.Combine(artifacts.RootPath, "appsettings.json"));

        await store.UpdateAsync(config => config with { DataSource = DataSourceKind.Synthetic });
        var saved = Prerequisite(await service.EvaluateSelectionAsync("market-data", null), "market-data-source");

        saved.Status.Should().Be(SetupPrerequisiteStatus.ConfiguredUnverified,
            "the host still runs the source it started with, so synthetic is not verified as running");
        saved.Detail.Should().Contain("'synthetic' is saved");
        saved.Remediation!.RequiresHostRestart.Should().BeTrue();

        await store.UpdateAsync(config => config with { DataSource = DataSourceKind.Alpaca });
        Prerequisite(await service.EvaluateSelectionAsync("market-data", null), "market-data-source")
            .Remediation!.RequiresHostRestart.Should().BeFalse();
    }

    private static SetupRemediationDto HistoryRemediation(params SetupHistoricalSourceEvidence[] sources)
    {
        var evidence = new SetupAssistantEvidence(
            new SetupEnvironmentDto("test", "linux", ".NET", "/tmp/appsettings.json", true, "/tmp/data", true, 10_000_000_000, "none", "synthetic", false, []),
            null, null, [], null, "synthetic", null,
            PriceHistory: new SetupPriceHistoryEvidence(SetupPriceHistoryState.Empty, 0, [], [], HistoricalSources: sources));
        return Prerequisite(SetupAssistantPlanner.Build(evidence, SetupAssistantProgress.Empty, DateTimeOffset.UnixEpoch), "price-history").Remediation!;
    }

    private static async Task<SetupAssistantService> CreateServiceAsync(
        string root,
        DataSourceKind source = DataSourceKind.Synthetic,
        FakeGate? gate = null,
        bool securityMasterConfigured = true,
        TimeSpan? timeout = null)
    {
        var path = Path.Combine(root, "appsettings.json");
        await File.WriteAllTextAsync(path, $$"""{ "DataRoot": {{System.Text.Json.JsonSerializer.Serialize(root)}}, "DataSource": "{{source}}" }""");
        var services = new ServiceCollection();
        if (gate is not null)
            services.AddSingleton<ISecurityValidationGateService>(gate);
        string[] domains = securityMasterConfigured ? ["security-master"] : [];
        return new SetupAssistantService(
            new ConfigStore(path),
            services.BuildServiceProvider(),
            brokerage: null,
            completedStarterKit: null,
            () => new PersistenceStatusSnapshot(PersistenceStatusSnapshot.None, domains, []),
            timeout ?? TimeSpan.FromSeconds(20),
            TimeProvider.System,
            localChecks: () => new Dictionary<string, SetupLifecycleCheckEvidence>
            {
                ["data-root"] = new(Meridian.Contracts.Lifecycle.LifecycleCheckStatus.Passing, "Data root is writable.")
            });
    }

    private static SetupCapabilityDto Research(SetupAssistantPlanDto plan) =>
        plan.Capabilities.Single(item => item.Id == "historical-research");

    private static SetupPrerequisiteDto Prerequisite(SetupAssistantPlanDto plan, string id) =>
        plan.Prerequisites.Single(item => item.Id == id);

    /// <summary>Accepts the listed tickers and blocks the rest, like the host's gate over a real store.</summary>
    private sealed class FakeGate(params string[] accepted) : ISecurityValidationGateService
    {
        private readonly NullSecurityValidationGateService _refuse = new();

        public HashSet<string> Accepted { get; } = new(accepted, StringComparer.OrdinalIgnoreCase);
        public Exception? Failure { get; init; }
        public bool Hangs { get; init; }
        public int PersistedSnapshots { get; private set; }

        public async Task<SecurityValidationGateResultDto> ValidateSymbolAsync(
            string symbol, SecurityValidationWorkflowDto workflow, string? workflowReference = null, string? actor = null,
            bool persistSnapshot = false, CancellationToken ct = default)
        {
            if (Failure is not null)
                throw Failure;
            if (Hangs)
                await new TaskCompletionSource().Task;
            if (persistSnapshot)
                PersistedSnapshots++;

            var result = await _refuse.ValidateSymbolAsync(symbol, workflow, ct: ct);
            return Accepted.Contains(symbol)
                ? result with { IsBlocked = false, IsResolved = true, Report = result.Report with { HasBlockingIssues = false, CriticalIssueCount = 0, Issues = [] } }
                : result;
        }

        public Task<SecurityValidationGateResultDto> ValidateSecurityAsync(
            Guid securityId, SecurityValidationWorkflowDto workflow, string? workflowReference = null, string? actor = null,
            bool persistSnapshot = false, string? symbol = null, CancellationToken ct = default) =>
            _refuse.ValidateSecurityAsync(securityId, workflow, ct: ct);
    }
}
