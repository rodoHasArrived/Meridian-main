using FluentAssertions;
using Meridian.Execution.PreTradeRisk;
using Meridian.Execution.Services;
using Meridian.Risk;
using Meridian.Ui.Shared.Services;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using NSubstitute;
using CoreConfigStore = Meridian.Application.UI.ConfigStore;

namespace Meridian.Tests.Risk;

/// <summary>
/// Pins the enforced pre-trade rule set the workstation composes, so moving the composition
/// between assemblies cannot silently drop, add or reorder a rule, and proves a host without any
/// UI assembly composes the same rule set from <see cref="PreTradeRiskServiceCollectionExtensions"/>.
/// </summary>
[Collection("Sequential")]
public sealed class PreTradeRiskCompositionParityTests
{
    /// <summary>
    /// The rule set the workstation composed before the composition moved out of Ui.Shared, in
    /// evaluation order (priority, then registration order): rule type, rule name and priority.
    /// </summary>
    private static readonly (string Type, string Name, int Priority)[] WorkstationRuleSet =
    [
        ("BrokeragePortfolioStateRule", "BrokeragePortfolioState", -100),
        ("AccountEntitlementRule", "AccountEntitlement", -90),
        ("FatFingerRule", "FatFinger", -10),
        ("PriceCollarRule", "PriceCollar", -9),
        ("BracketChildLimbRule", "BracketChildLimbs", -8),
        ("DrawdownGuardrailRule", "DrawdownCircuitBreaker", 0),
        ("DailyLossLimitRule", "DailyLossLimit", 0),
        ("OrderRateThrottle", "OrderRateThrottle", 0),
        ("RequiredLiveLimitsRule", "RequiredLiveLimits", 0),
        ("PositionLimitRule", "PositionLimit", 0),
        ("GrossExposureRule", "GrossExposure", 0),
        ("SymbolConcentrationRule", "SymbolConcentration", 0),
        ("OrderNotionalRule", "OrderNotional", 0),
        // Composed when the host provides per-run budgets (the workstation always does).
        ("StrategyRunBudgetRule", "StrategyRunBudget", 0),
        // Host-contributed IRiskRule registrations always follow the built-in rules.
        ("HostRule", "HostContributedRule", 0),
    ];

    [Fact]
    public async Task AddWorkstationSharedServices_ComposesTheSameRuleSetInTheSameOrder()
    {
        using var environment = new Meridian.Tests.Application.Composition.EnvironmentVariableScope(
            "ASPNETCORE_ENVIRONMENT",
            "Test");
        var (services, snapshotRoot) = CreateWorkstationServices();
        var hostRule = Substitute.For<IRiskRule>();
        hostRule.RuleName.Returns("HostContributedRule");
        services.AddSingleton<IRiskRule>(hostRule);

        services.AddWorkstationSharedServices();

        try
        {
            await using var provider = services.BuildServiceProvider();

            var validator = provider.GetRequiredService<Meridian.Execution.IRiskValidator>()
                .Should().BeOfType<CompositeRiskValidator>().Subject;
            var composed = validator.Rules
                // The host rule is a substitute, whose proxy type name is not stable.
                .Select(static rule => (
                    Type: rule.RuleName == "HostContributedRule" ? "HostRule" : rule.GetType().Name,
                    Name: rule.RuleName,
                    rule.Priority))
                .ToArray();

            composed.Should().Equal(WorkstationRuleSet, string.Join(", ", composed.Select(static r => $"(\"{r.Type}\", \"{r.Name}\", {r.Priority})")));
            provider.GetRequiredService<IPortfolioExposureProvider>().Should().BeOfType<AggregatePortfolioExposureProvider>();
            provider.GetRequiredService<IPreTradeRiskLimits>()
                .Should().BeSameAs(provider.GetRequiredService<RiskRuleRuntimeService>(),
                    "the dashboard and the enforced rules must read one threshold source");
            provider.GetRequiredService<IBrokerageExposureSource>()
                .Should().BeSameAs(provider.GetRequiredService<LiveBrokeragePortfolioSyncService>());
            provider.GetRequiredService<ICircuitBreakerTripHandler>().Should().BeOfType<KillSwitchSweepTripHandler>();
            provider.GetRequiredService<Meridian.Execution.Services.IRiskEscalationQueue>()
                .Should().BeSameAs(provider.GetRequiredService<RiskEscalationQueueService>());
        }
        finally
        {
            TryDelete(snapshotRoot);
        }
    }

    [Fact]
    public async Task AddPreTradeRiskRules_WithoutUiServices_ComposesTheWorkstationRuleSet()
    {
        var (services, limits) = CreateHeadlessServices();
        var hostRule = Substitute.For<IRiskRule>();
        hostRule.RuleName.Returns("HostContributedRule");
        services.AddSingleton<IRiskRule>(hostRule);

        services.AddPreTradeRiskRules();
        await using var provider = services.BuildServiceProvider();

        var validator = provider.GetRequiredService<Meridian.Execution.IRiskValidator>()
            .Should().BeOfType<CompositeRiskValidator>().Subject;
        validator.Rules
            .Select(static rule => (
                Type: rule.RuleName == "HostContributedRule" ? "HostRule" : rule.GetType().Name,
                Name: rule.RuleName,
                rule.Priority))
            .Should().Equal(WorkstationRuleSet);
        provider.GetRequiredService<IPortfolioExposureProvider>().Should().BeOfType<AggregatePortfolioExposureProvider>();
        provider.GetRequiredService<ICircuitBreakerTripHandler>().Should().BeOfType<KillSwitchSweepTripHandler>();
        limits.OrderRateUsageProbe.Should().NotBeNull("the reported order rate must come from the enforcing throttle");
        limits.OrderRateUsageProbe!().Should().Be(0);
    }

    [Fact]
    public async Task AddPreTradeRiskRules_WithoutPositionTracker_OmitsOnlyThePositionLimitBackStop()
    {
        var (services, _) = CreateHeadlessServices(withPositionTracker: false);

        services.AddPreTradeRiskRules();
        await using var provider = services.BuildServiceProvider();

        var validator = (CompositeRiskValidator)provider.GetRequiredService<Meridian.Execution.IRiskValidator>();
        validator.Rules.Select(static rule => rule.RuleName).Should().Equal(
            WorkstationRuleSet
                .Where(static rule => rule.Name is not ("PositionLimit" or "HostContributedRule"))
                .Select(static rule => rule.Name));
    }

    [Fact]
    public async Task AddPreTradeRiskRules_WithoutThresholdSource_FailsAtResolutionRatherThanApproving()
    {
        var (services, _) = CreateHeadlessServices();
        services.RemoveAll<IPreTradeRiskLimits>();

        services.AddPreTradeRiskRules();
        await using var provider = services.BuildServiceProvider();

        provider.Invoking(static p => p.GetRequiredService<Meridian.Execution.IRiskValidator>())
            .Should().Throw<InvalidOperationException>()
            .WithMessage($"*{nameof(IPreTradeRiskLimits)}*");
    }

    [Fact]
    public async Task AddPreTradeRiskRules_BrokerageGatewayWithoutBrokerSource_FailsClosed()
    {
        var (services, _) = CreateHeadlessServices();
        services.AddSingleton<Meridian.Execution.Sdk.IExecutionGateway>(
            Substitute.For<Meridian.Execution.Sdk.IBrokerageGateway>());

        services.AddPreTradeRiskRules();
        await using var provider = services.BuildServiceProvider();

        var snapshot = provider.GetRequiredService<IPortfolioExposureProvider>().GetSnapshot(AccountId);
        snapshot.IsBrokerageSnapshot.Should().BeTrue("broker holdings, not local projections, are the authority");
        snapshot.IsComplete.Should().BeFalse();

        var decision = await EvaluateAsync(provider, "BrokeragePortfolioState", Order(AccountId));
        decision.IsApproved.Should().BeFalse();
        decision.IsNotApplicable.Should().BeFalse();
        decision.Code.Should().Be("BROKER_PORTFOLIO_BLOCKED");
        decision.RejectReason.Should().Contain(nameof(IBrokerageExposureSource));

        // An order without an account is blocked too, not waved through.
        (await EvaluateAsync(provider, "BrokeragePortfolioState", Order(null))).Code
            .Should().Be("BROKER_PORTFOLIO_BLOCKED");
    }

    [Fact]
    public async Task AddPreTradeRiskRules_NonBrokerageGatewayWithoutBrokerSource_LeavesBrokerGatesNotApplicable()
    {
        var (services, _) = CreateHeadlessServices();
        services.AddSingleton(Substitute.For<Meridian.Execution.Sdk.IExecutionGateway>());

        services.AddPreTradeRiskRules();
        await using var provider = services.BuildServiceProvider();

        provider.GetRequiredService<IPortfolioExposureProvider>().GetSnapshot(AccountId)
            .IsBrokerageSnapshot.Should().BeFalse();
        (await EvaluateAsync(provider, "BrokeragePortfolioState", Order(AccountId)))
            .IsNotApplicable.Should().BeTrue();
    }

    [Fact]
    public async Task AddPreTradeRiskRules_BrokerageGatewayWithHostBrokerSource_ReadsTheHostSource()
    {
        var (services, _) = CreateHeadlessServices();
        services.AddSingleton<Meridian.Execution.Sdk.IExecutionGateway>(
            Substitute.For<Meridian.Execution.Sdk.IBrokerageGateway>());
        var readiness = Substitute.For<IBrokerageExposureReadiness>();
        readiness.IsReady.Returns(false);
        readiness.BlockingReasons.Returns(["host source says not reconciled"]);
        var source = Substitute.For<IBrokerageExposureSource>();
        source.IsActive.Returns(true);
        source.GetExposureReadiness(AccountId).Returns(readiness);
        services.AddSingleton(source);

        services.AddPreTradeRiskRules();
        await using var provider = services.BuildServiceProvider();

        var decision = await EvaluateAsync(provider, "BrokeragePortfolioState", Order(AccountId));
        decision.Code.Should().Be("BROKER_PORTFOLIO_BLOCKED");
        decision.RejectReason.Should().Be("host source says not reconciled");
        source.Received().GetExposureReadiness(AccountId);
    }

    [Fact]
    public async Task AddPreTradeRiskRules_KeepsAHostRegisteredValidator()
    {
        var (services, _) = CreateHeadlessServices();
        var hostValidator = Substitute.For<Meridian.Execution.IRiskValidator>();
        services.AddSingleton(hostValidator);

        services.AddPreTradeRiskRules();
        await using var provider = services.BuildServiceProvider();

        provider.GetRequiredService<Meridian.Execution.IRiskValidator>().Should().BeSameAs(hostValidator);
    }

    [Fact]
    public void PreTradeRiskComposition_IsOwnedByExecutionRatherThanTheUiAssembly()
    {
        var owner = typeof(PreTradeRiskServiceCollectionExtensions).Assembly;

        owner.GetName().Name.Should().Be("Meridian.Execution");
        typeof(AggregatePortfolioExposureProvider).Assembly.Should().BeSameAs(owner);
        typeof(DrawdownGuardrailRule).Assembly.Should().BeSameAs(owner);
        owner.GetReferencedAssemblies().Select(static reference => reference.Name)
            .Should().NotContain(["Meridian.Ui.Shared", "Meridian.Strategies"]);
    }

    private static readonly Guid AccountId = Guid.Parse("6f0d5a8e-3c1b-4a7e-9d2f-1b2c3d4e5f60");

    private static Meridian.Execution.Sdk.OrderRequest Order(Guid? fundAccountId) => new()
    {
        Symbol = "AAPL",
        Side = Meridian.Execution.Sdk.OrderSide.Buy,
        Type = Meridian.Execution.Sdk.OrderType.Limit,
        Quantity = 1m,
        LimitPrice = 100m,
        FundAccountId = fundAccountId,
    };

    private static Task<Meridian.Execution.RiskValidationResult> EvaluateAsync(
        IServiceProvider provider, string ruleName, Meridian.Execution.Sdk.OrderRequest order)
    {
        var validator = (CompositeRiskValidator)provider.GetRequiredService<Meridian.Execution.IRiskValidator>();
        return validator.Rules.Single(rule => rule.RuleName == ruleName).EvaluateAsync(order);
    }

    private static (ServiceCollection Services, IPreTradeRiskLimits Limits) CreateHeadlessServices(
        bool withPositionTracker = true)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        var limits = Substitute.For<IPreTradeRiskLimits>();
        limits.GetInactiveControls().Returns([]);
        services.AddSingleton(limits);
        var positions = Substitute.For<IExposurePositionSource>();
        positions.GetExposurePositions().Returns([]);
        services.AddSingleton(positions);
        services.AddSingleton(Substitute.For<Meridian.Risk.Rules.IDailyPnlSource>());
        services.AddSingleton(new Meridian.Risk.Rules.DailyLossLimitOptions());
        services.AddSingleton(Substitute.For<Meridian.Execution.Sdk.IStrategyRunBudgetSource>());
        services.AddSingleton<Meridian.Execution.Models.IPortfolioState>(new PaperTradingPortfolio(100_000m));
        if (withPositionTracker)
        {
            services.AddSingleton<Meridian.Execution.Sdk.IPositionTracker>(sp =>
                new PortfolioStatePositionTracker(sp.GetRequiredService<Meridian.Execution.Models.IPortfolioState>()));
        }

        return (services, limits);
    }

    private static (ServiceCollection Services, string SnapshotRoot) CreateWorkstationServices()
    {
        var root = Path.Combine(Path.GetTempPath(), "Meridian.Tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var configPath = Path.Combine(root, "appsettings.json");
        File.WriteAllText(configPath, "{}");

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton(new CoreConfigStore(configPath));
        // Registered before composition so the TryAdd inside leaves it alone: without this the
        // service writes its snapshot to the operator's real LocalApplicationData profile.
        services.AddSingleton(new RiskRuleRuntimeOptions(Path.Combine(root, "risk-rules.json")));
        services.AddSingleton(new PaperTradingPortfolio(100_000m));
        services.AddSingleton<Meridian.Execution.Models.IPortfolioState>(sp =>
            sp.GetRequiredService<PaperTradingPortfolio>());
        // The position-limit back-stop is composed only when a tracker exists.
        services.AddSingleton<Meridian.Execution.Sdk.IPositionTracker>(sp =>
            new PortfolioStatePositionTracker(sp.GetRequiredService<Meridian.Execution.Models.IPortfolioState>()));
        return (services, root);
    }

    private static void TryDelete(string directory)
    {
        try
        {
            Directory.Delete(directory, recursive: true);
        }
        catch (IOException)
        {
            // A leftover temp directory must not fail the test run.
        }
    }
}
