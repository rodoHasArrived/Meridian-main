using System.Text.Json;
using Meridian.Wpf.Tests.Features;
using Meridian.Application.SecurityMaster;
using Meridian.Backtesting;
using Meridian.Backtesting.Engine;
using Meridian.Backtesting.Sdk;
using Meridian.Backtesting.WalkForward;
using Meridian.Contracts.Backtesting;
using Meridian.Contracts.Domain.Events;
using Meridian.Contracts.Domain.Models;
using Meridian.Contracts.SecurityMaster;
using Meridian.Contracts.Services;
using Meridian.Core.Serialization;
using Meridian.Domain.Events;
using Meridian.Infrastructure.Adapters.Polygon;
using Meridian.Storage.Ledger;
using Meridian.Strategies.Interfaces;
using Meridian.Strategies.Services;
using Meridian.Tests.Infrastructure;
using Meridian.Ui.Shared.Services;
using Meridian.Wpf.Features.Strategy;
using Meridian.Wpf.Services;
using Meridian.Wpf.ViewModels;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Meridian.Wpf.Tests.Features.Strategy;

public sealed class StrategyFeatureServiceRegistrationTests : TempDirectoryTestBase
{
    private static readonly DateOnly From = new(2024, 1, 2);
    private static readonly DateOnly Through = From.AddDays(3);
    private const string Symbol = "ABC";

    [Fact]
    public async Task Register_WithSecurityMasterContracts_ResolvesOneCanonicalAdjustmentService()
    {
        using var env = new EnvironmentVariableScope()
            .Set("MERIDIAN_SECURITY_MASTER_CONNECTION_STRING", "Host=localhost;Database=unused");
        var services = new ServiceCollection();
        new StrategyFeatureModule().Register(services);
        var securityId = Guid.NewGuid();
        var aggregateQuery = Substitute.For<ISecurityMasterQueryService>();
        var corporateActions = Substitute.For<ISecurityCorporateActionsQueryService>();
        corporateActions.GetCorporateActionsAsync(securityId, Arg.Any<CancellationToken>())
            .Returns((IReadOnlyList<CorporateActionDto>)Array.Empty<CorporateActionDto>());
        var resolver = Substitute.For<Meridian.Contracts.SecurityMaster.ISecurityResolver>();
        resolver.ResolveAsync(Arg.Any<ResolveSecurityRequest>(), Arg.Any<CancellationToken>())
            .Returns(securityId);
        services.AddSingleton(aggregateQuery);
        services.AddSingleton(corporateActions);
        services.AddSingleton(resolver);
        services.AddSingleton<ILogger<CorporateActionAdjustmentService>>(NullLogger<CorporateActionAdjustmentService>.Instance);
        using var provider = services.BuildServiceProvider();

        // The single public constructor takes Contracts-owned types, and every parameter is
        // resolvable after the module registers its services.
        var constructors = typeof(CorporateActionAdjustmentService).GetConstructors();
        constructors.Should().ContainSingle();
        foreach (var parameter in constructors.SelectMany(constructor => constructor.GetParameters()))
            provider.GetService(parameter.ParameterType).Should().NotBeNull();

        var adjustment = provider.GetRequiredService<CorporateActionAdjustmentService>();
        provider.GetRequiredService<ICorporateActionAdjustmentService>().Should().BeSameAs(adjustment);
        provider.GetRequiredService<Meridian.Contracts.SecurityMaster.ILivePositionCorporateActionAdjuster>().Should().BeSameAs(adjustment);
        provider.GetRequiredService<CorporateActionAdjustmentService>().Should().BeSameAs(adjustment);
        await adjustment.PrepareAsync([], "SPY", new DateTimeOffset(2026, 1, 2, 0, 0, 0, TimeSpan.Zero));

        _ = corporateActions.Received(1).GetCorporateActionsAsync(securityId, Arg.Any<CancellationToken>());
        _ = resolver.Received(1).ResolveAsync(Arg.Any<ResolveSecurityRequest>(), Arg.Any<CancellationToken>());
        aggregateQuery.ReceivedCalls().Should().BeEmpty();
    }

    [Fact]
    public void Register_WithoutSecurityMasterConnection_ShouldOwnStrategyServicesWithConfiguredLifetimes()
    {
        using var env = new EnvironmentVariableScope().Set("MERIDIAN_SECURITY_MASTER_CONNECTION_STRING", null);
        var services = new ServiceCollection();

        new StrategyFeatureModule().Register(services);

        services.SingleDescriptor<ISecurityMasterService>().Lifetime.Should().Be(ServiceLifetime.Singleton);
        services.SingleDescriptor<ISecurityMasterImportService>().Lifetime.Should().Be(ServiceLifetime.Singleton);
        services.SingleDescriptor<ITradingParametersBackfillService>().Lifetime.Should().Be(ServiceLifetime.Singleton);
        services.SingleDescriptor<IStrategyRepository>().Lifetime.Should().Be(ServiceLifetime.Singleton);
        services.SingleDescriptor<StrategyRunReadService>().Lifetime.Should().Be(ServiceLifetime.Singleton);
        services.SingleDescriptor<StrategyRunContinuityService>().Lifetime.Should().Be(ServiceLifetime.Singleton);
        services.SingleDescriptor<WorkstationWorkflowSummaryService>().Lifetime.Should().Be(ServiceLifetime.Singleton);
        services.SingleDescriptor<IWorkstationStrategyBriefingApiClient>().Lifetime.Should().Be(ServiceLifetime.Singleton);
        services.SingleDescriptor<IWorkstationOperatorInboxApiClient>().Lifetime.Should().Be(ServiceLifetime.Singleton);
        services.SingleDescriptor<IStrategyBriefingWorkspaceService>().Lifetime.Should().Be(ServiceLifetime.Singleton);
        services.SingleDescriptor<StrategyRunWorkspaceService>().Lifetime.Should().Be(ServiceLifetime.Singleton);
        services.SingleDescriptor<BacktestDataAvailabilityService>().Lifetime.Should().Be(ServiceLifetime.Singleton);
        services.SingleDescriptor<BacktestService>().Lifetime.Should().Be(ServiceLifetime.Singleton);
        services.SingleDescriptor<IBacktestPreflightService>().Lifetime.Should().Be(ServiceLifetime.Singleton);
        services.SingleDescriptor<ILedgerJournalLogFactory>().Lifetime.Should().Be(ServiceLifetime.Singleton);
        services.SingleDescriptor<Func<BacktestRequest, BacktestEngine>>().Lifetime.Should().Be(ServiceLifetime.Singleton);
        services.SingleDescriptor<RunMatViewModel>().Lifetime.Should().Be(ServiceLifetime.Transient);
        services.SingleDescriptor<StrategyRunBrowserViewModel>().Lifetime.Should().Be(ServiceLifetime.Transient);
        services.SingleDescriptor<StrategyRunDetailViewModel>().Lifetime.Should().Be(ServiceLifetime.Transient);
        services.SingleDescriptor<StrategyRunPortfolioViewModel>().Lifetime.Should().Be(ServiceLifetime.Transient);
        services.SingleDescriptor<StrategyRunLedgerViewModel>().Lifetime.Should().Be(ServiceLifetime.Transient);
        services.SingleDescriptor<CashFlowViewModel>().Lifetime.Should().Be(ServiceLifetime.Transient);
        services.SingleDescriptor<BacktestViewModel>().Lifetime.Should().Be(ServiceLifetime.Transient);
        services.SingleDescriptor<BatchBacktestViewModel>().Lifetime.Should().Be(ServiceLifetime.Transient);
        services.SingleDescriptor<ChartingPageViewModel>().Lifetime.Should().Be(ServiceLifetime.Transient);
        services.SingleDescriptor<TickerStripViewModel>().Lifetime.Should().Be(ServiceLifetime.Transient);
        services.SingleDescriptor<QuantScriptViewModel>().Lifetime.Should().Be(ServiceLifetime.Transient);
    }

    [Fact]
    public async Task DesktopAndSharedHost_ReplayTheSameIdentityAndActions_AndRetainJournalEvidence()
    {
        using var env = new EnvironmentVariableScope().Set("MERIDIAN_SECURITY_MASTER_CONNECTION_STRING", null);
        var firstRoot = Path.Combine(TestDataRoot, "first");
        var secondRoot = Path.Combine(TestDataRoot, "second");
        await WriteBarsAsync(firstRoot, firstPrice: 100m);
        await WriteBarsAsync(secondRoot, firstPrice: 200m);

        var securityId = Guid.NewGuid();
        var identity = Substitute.For<ISecurityIdentityQueryService>();
        var windowStart = new DateTimeOffset(From.ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc));
        var windowEnd = new DateTimeOffset(Through.ToDateTime(TimeOnly.MaxValue, DateTimeKind.Utc));
        identity.FindTickerOwnersAsync(Symbol, windowStart, windowEnd, Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<IReadOnlyList<SecurityIdentityClaim>?>([new(securityId, true)]));
        var security = new SecurityDetailDto(securityId, "Equity", SecurityStatusDto.Active, Symbol, "USD",
            default, default, [new SecurityIdentifierDto(SecurityIdentifierKind.Ticker, Symbol, true, DateTimeOffset.MinValue)],
            [], 1, DateTimeOffset.MinValue, null);
        identity.GetByIdentifierAsync(SecurityIdentifierKind.Ticker, Symbol, null,
                Arg.Any<CancellationToken>(), Arg.Any<DateTimeOffset?>())
            .Returns(Task.FromResult<SecurityDetailDto?>(security));
        var actions = Substitute.For<ISecurityCorporateActionsQueryService>();
        IReadOnlyList<CorporateActionDto> confirmedActions =
        [
            new(Guid.NewGuid(), securityId, "StockSplit", From.AddDays(1), null, null, "USD", 2m,
                null, null, null, null, null, null, LifecycleState: CorporateActionLifecycleStates.Confirmed),
            new(Guid.NewGuid(), securityId, "Dividend", From.AddDays(2), null, 1m, "USD", null,
                null, null, null, null, null, null, LifecycleState: CorporateActionLifecycleStates.Confirmed)
        ];
        actions.GetCorporateActionsAsync(securityId, Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(confirmedActions));
        var journals = new FileLedgerJournalLogFactory(TestOutputDir);
        var desktopServices = CreateServices();
        new StrategyFeatureModule().Register(desktopServices);
        var sharedServices = CreateServices();
        sharedServices.AddWorkstationSharedServices(new ConfigurationBuilder().Build());
        using var desktopHost = desktopServices.BuildServiceProvider();
        using var sharedHost = sharedServices.BuildServiceProvider();

        var desktop = desktopHost.GetRequiredService<BacktestService>();
        var request = CreateRequest(firstRoot) with { LedgerJournalScopeId = "desktop" };
        var desktopStrategy = new ReplayProbe();
        BacktestResult? notified = null;
        desktop.BacktestCompleted += (_, result) => notified = result;
        var desktopResult = (await desktop.RunAsync(request, desktopStrategy))!;
        desktop.LastResult.Should().BeSameAs(desktopResult);
        notified.Should().BeSameAs(desktopResult);
        // Without a connection string the desktop's Security Master reports itself unavailable, so its
        // preflight stands down. The engine reads the owner twice: for the terms, and for the corporate actions.
        _ = identity.Received(2).FindTickerOwnersAsync(Symbol, windowStart, windowEnd, Arg.Any<CancellationToken>());

        var factory = sharedHost.GetRequiredService<Func<BacktestRequest, BacktestEngine>>();
        var sharedRequest = request with { LedgerJournalScopeId = "shared" };
        var sharedEngine = factory(sharedRequest);
        sharedEngine.CanonicalCorporateActionQueries.Should().BeSameAs(actions);
        var sharedStrategy = new ReplayProbe();
        var sharedResult = await sharedEngine.RunAsync(sharedRequest, sharedStrategy);

        desktopStrategy.Prices.Should().Equal(100m, 50m, 50m, 50m);
        sharedStrategy.Prices.Should().Equal(desktopStrategy.Prices);
        foreach (var result in new[] { desktopResult, sharedResult })
        {
            result.Request.AssetEvents.Should().HaveCount(2);
            result.Snapshots[^1].Positions[Symbol].Quantity.Should().Be(20);
            result.Snapshots[^1].Cash.Should().Be(99_020m);
            result.Metrics.FinalEquity.Should().Be(100_020m);
            var journal = await journals.VerifyAsync(result.Request.LedgerJournalScopeId!);
            journal.Should().NotBeNull();
            journal!.IsIntact.Should().BeTrue();
            journal.EntryCount.Should().BeGreaterThan(0);
        }

        // The shared host's preflight applies the engine's ownership rule, so that run adds three.
        _ = identity.Received(5).FindTickerOwnersAsync(Symbol, windowStart, windowEnd, Arg.Any<CancellationToken>());
        _ = identity.Received().GetByIdentifierAsync(SecurityIdentifierKind.Ticker, Symbol, null,
            Arg.Any<CancellationToken>(), Arg.Any<DateTimeOffset?>());
        _ = actions.Received(2).GetCorporateActionsAsync(securityId, Arg.Any<CancellationToken>());

        var secondRequest = request with { DataRoot = secondRoot, LedgerJournalScopeId = null };
        var secondDesktopStrategy = new ReplayProbe();
        await desktop.RunAsync(secondRequest, secondDesktopStrategy);
        var secondSharedStrategy = new ReplayProbe();
        await factory(secondRequest).RunAsync(secondRequest, secondSharedStrategy);
        secondDesktopStrategy.Prices.Should().Equal(200m, 100m, 100m, 100m);
        secondSharedStrategy.Prices.Should().Equal(secondDesktopStrategy.Prices);

        ServiceCollection CreateServices()
        {
            var services = new ServiceCollection();
            services.AddLogging();
            services.AddSingleton(identity);
            services.AddSingleton(actions);
            services.AddSingleton<ILedgerJournalLogFactory>(journals);
            return services;
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Preflight_BlocksBeforeStrategyInitializationOrJournalCreation(bool desktopHost)
    {
        using var env = new EnvironmentVariableScope().Set("MERIDIAN_SECURITY_MASTER_CONNECTION_STRING", null);
        await WriteBarsAsync(TestDataRoot, firstPrice: 100m);
        var services = new ServiceCollection();
        services.AddLogging();
        var journals = Substitute.For<ILedgerJournalLogFactory>();
        services.AddSingleton(journals);
        if (desktopHost)
            new StrategyFeatureModule().Register(services);
        else
            services.AddWorkstationSharedServices(new ConfigurationBuilder().Build());

        using var provider = services.BuildServiceProvider();
        var strategy = new ReplayProbe();
        var request = CreateRequest(TestDataRoot) with
        {
            DefaultExecutionModel = ExecutionModel.OrderBook,
            LedgerJournalScopeId = "blocked"
        };
        Func<Task> run = desktopHost
            ? () => provider.GetRequiredService<BacktestService>().RunAsync(request, strategy)
            : () => provider.GetRequiredService<Func<BacktestRequest, BacktestEngine>>()(request).RunAsync(request, strategy);

        await run.Should().ThrowAsync<InvalidOperationException>()
            .WithMessage("*Backtest preflight failed*Level 2 replay data is missing*");
        strategy.Initialized.Should().BeFalse();
        journals.ReceivedCalls().Should().BeEmpty();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task DesktopCancellation_ReachesTheEngineThroughTheHostPreflightOverride(bool cancelFromCaller)
    {
        using var env = new EnvironmentVariableScope().Set("MERIDIAN_SECURITY_MASTER_CONNECTION_STRING", null);
        var services = new ServiceCollection();
        services.AddLogging();
        var preflight = new BlockingPreflight();
        services.AddSingleton<IBacktestPreflightService>(preflight);
        services.AddSingleton(Substitute.For<ILedgerJournalLogFactory>());
        new StrategyFeatureModule().Register(services);
        using var provider = services.BuildServiceProvider();
        provider.GetRequiredService<IBacktestPreflightService>().Should().BeSameAs(preflight);

        var desktop = provider.GetRequiredService<BacktestService>();
        using var caller = new CancellationTokenSource();
        var strategy = new ReplayProbe();
        var cancelled = 0;
        var completed = 0;
        desktop.BacktestCancelled += (_, _) => cancelled++;
        desktop.BacktestCompleted += (_, _) => completed++;
        var run = desktop.RunAsync(CreateRequest(TestDataRoot), strategy, ct: caller.Token);
        try
        {
            var first = await Task.WhenAny(preflight.Entered, run).WaitAsync(TimeSpan.FromSeconds(5));
            if (first == run)
                await run; // Surface engine construction errors before asserting that preflight started.
            first.Should().BeSameAs(preflight.Entered);
            var engineToken = await preflight.Entered;
            desktop.IsRunning.Should().BeTrue();
            if (cancelFromCaller)
                caller.Cancel();
            else
                desktop.Cancel();

            (await run.WaitAsync(TimeSpan.FromSeconds(5))).Should().BeNull();
            engineToken.IsCancellationRequested.Should().BeTrue();
            strategy.Initialized.Should().BeFalse();
            desktop.IsRunning.Should().BeFalse();
            desktop.LastResult.Should().BeNull();
            cancelled.Should().Be(1);
            completed.Should().Be(0);
        }
        finally
        {
            caller.Cancel();
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task DesktopEntryPoints_UseTheHostFactoryForSingleBatchAndWalkForward(bool registerOverrideFirst)
    {
        using var env = new EnvironmentVariableScope().Set("MERIDIAN_SECURITY_MASTER_CONNECTION_STRING", null);
        await WriteBarsAsync(TestDataRoot, firstPrice: 100m);
        var defaults = new ServiceCollection();
        defaults.AddLogging();
        defaults.AddMeridianBacktesting();
        using var defaultHost = defaults.BuildServiceProvider();
        var defaultFactory = defaultHost.GetRequiredService<Func<BacktestRequest, BacktestEngine>>();

        var observed = new List<BacktestRequest>();
        Func<BacktestRequest, BacktestEngine> hostFactory = request =>
        {
            observed.Add(request);
            return defaultFactory(request);
        };
        var services = new ServiceCollection();
        services.AddLogging();
        if (registerOverrideFirst)
            services.AddSingleton(hostFactory);
        new StrategyFeatureModule().Register(services);
        if (!registerOverrideFirst)
            services.AddSingleton(hostFactory);
        using var provider = services.BuildServiceProvider();
        provider.GetRequiredService<Func<BacktestRequest, BacktestEngine>>().Should().BeSameAs(hostFactory);

        var request = CreateRequest(TestDataRoot) with { ApplyStoredCorporateActions = false };
        (await provider.GetRequiredService<BacktestService>().RunAsync(request, new ReplayProbe()))
            .Should().NotBeNull();
        var batch = await provider.GetRequiredService<IBatchBacktestService>().RunBatchAsync(
            new BatchBacktestRequest
            {
                BaseRequest = request,
                StrategyDescriptor = "Synthetic replay probe",
                StrategyFactory = _ => new ReplayProbe(),
                ParameterGrid = [new()]
            }, new Progress<BatchBacktestProgress>(), CancellationToken.None);
        batch.Runs.Should().ContainSingle().Which.Result.Should().NotBeNull();

        var walk = await provider.GetRequiredService<IWalkForwardService>().RunAsync(new WalkForwardRequest
        {
            BaseRequest = request,
            StrategyDescriptor = "Synthetic replay probe",
            StrategyFactory = _ => new ReplayProbe(),
            ParameterGrid = [new()],
            TrainingDays = 2,
            TestDays = 2,
            Objective = WalkForwardObjective.TotalReturn
        });
        walk.Windows.Should().ContainSingle().Which.TestResult.Should().NotBeNull();
        observed.Should().OnlyContain(run => run.DataRoot == TestDataRoot);
        observed.Select(run => (run.From, run.To)).Should().Equal(
            (From, Through), (From, Through), (From, From.AddDays(1)), (From.AddDays(2), Through));
    }

    private static BacktestRequest CreateRequest(string dataRoot) =>
        new(From, Through, Symbols: [Symbol], DataRoot: dataRoot, FillTiming: FillTiming.SameBar,
            SlippageBasisPoints: 0m, CommissionKind: BacktestCommissionKind.Free);

    private static Task WriteBarsAsync(string root, decimal firstPrice)
    {
        var symbolRoot = Path.Combine(root, Symbol);
        Directory.CreateDirectory(symbolRoot);
        var bars = Enumerable.Range(0, 4).Select(index =>
        {
            var date = From.AddDays(index);
            var timestamp = new DateTimeOffset(date.ToDateTime(new TimeOnly(16, 0)), TimeSpan.Zero);
            var price = index == 0 ? firstPrice : firstPrice / 2;
            var bar = new HistoricalBar(Symbol, date, price, price, price, price, 10_000, "synthetic",
                PriceBasis: HistoricalPriceBasis.Raw);
            return JsonSerializer.Serialize(MarketEvent.HistoricalBar(timestamp, Symbol, bar, "synthetic"),
                MarketDataJsonContext.HighPerformanceOptions);
        });
        return File.WriteAllLinesAsync(Path.Combine(symbolRoot, $"{Symbol}_bars_{From:yyyy-MM-dd}.jsonl"), bars);
    }

    private sealed class BlockingPreflight : IBacktestPreflightService
    {
        private readonly TaskCompletionSource<CancellationToken> _entered =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource<BacktestPreflightReportV2Dto> _result =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task<CancellationToken> Entered => _entered.Task;

        public Task<BacktestPreflightReportV2Dto> RunAsync(
            BacktestPreflightRequestDto request,
            CancellationToken ct = default)
        {
            _entered.SetResult(ct);
            return _result.Task.WaitAsync(ct);
        }
    }

    private sealed class ReplayProbe : IBacktestStrategy
    {
        public string Name => "Synthetic replay probe";
        public bool Initialized { get; private set; }
        public List<decimal> Prices { get; } = [];

        public void Initialize(IBacktestContext ctx) => Initialized = true;

        public void OnBar(HistoricalBar bar, IBacktestContext ctx)
        {
            Prices.Add(bar.Close);
            if (Prices.Count == 1)
                ctx.PlaceMarketOrder(bar.Symbol, 10);
        }

        public void OnTrade(Trade trade, IBacktestContext ctx) { }
        public void OnQuote(BboQuotePayload quote, IBacktestContext ctx) { }
        public void OnOrderBook(LOBSnapshot snapshot, IBacktestContext ctx) { }
        public void OnOrderFill(FillEvent fill, IBacktestContext ctx) { }
        public void OnDayEnd(DateOnly date, IBacktestContext ctx) { }
        public void OnFinished(IBacktestContext ctx) { }
    }

    private sealed class EnvironmentVariableScope : IDisposable
    {
        private readonly Dictionary<string, string?> _originalValues = new(StringComparer.Ordinal);

        public EnvironmentVariableScope Set(string name, string? value)
        {
            if (!_originalValues.ContainsKey(name))
            {
                _originalValues[name] = Environment.GetEnvironmentVariable(name);
            }

            Environment.SetEnvironmentVariable(name, value);
            return this;
        }

        public void Dispose()
        {
            foreach (var entry in _originalValues)
            {
                Environment.SetEnvironmentVariable(entry.Key, entry.Value);
            }
        }
    }
}
