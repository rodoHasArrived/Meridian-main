using Meridian.Contracts.SecurityMaster;
using Meridian.Contracts.Services;
using Meridian.Execution.Adapters;
using Meridian.Execution.Events;
using Meridian.Execution.Interfaces;
using Meridian.Execution.Sdk;
using Meridian.Execution.Services;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Meridian.Execution;

/// <summary>
/// DI registration helpers for the brokerage execution layer.
/// Registers brokerage gateways, the OMS, and the read-only <see cref="IOrderGateway"/>
/// adapter that bridges <see cref="IBrokerageGateway"/> into the existing
/// execution framework.
/// </summary>
public static class BrokerageServiceRegistration
{
    /// <summary>
    /// Registers the brokerage execution layer services.
    /// </summary>
    /// <param name="services">The DI service collection.</param>
    /// <param name="configure">Optional configuration action.</param>
    /// <returns>The service collection for chaining.</returns>
    public static IServiceCollection AddBrokerageExecution(
        this IServiceCollection services,
        Action<BrokerageConfiguration>? configure = null)
    {
        var config = new BrokerageConfiguration();
        configure?.Invoke(config);
        services.AddSingleton(config);

        // Register IExecutionGateway for the OMS (OrderManagementSystem).
        // For paper mode, use the Execution-layer PaperTradingGateway which implements IExecutionGateway.
        // For live mode, the IBrokerageGateway itself implements IExecutionGateway.
        services.TryAddSingleton<IExecutionGateway>(sp =>
        {
            var brokerageConfig = sp.GetRequiredService<BrokerageConfiguration>();
            if (!brokerageConfig.LiveExecutionEnabled
                || BrokerageOrderPlacementGate.ResolveExecutionMode(brokerageConfig) == ExecutionMode.Paper)
            {
                var securityMaster = sp.GetService<ISecurityMasterQueryService>();
                return new PaperTradingGateway(
                    sp.GetRequiredService<ILogger<PaperTradingGateway>>(),
                    securityMaster: sp.GetService<ISecurityTradingParametersQueryService>() ?? securityMaster,
                    options: sp.GetService<Adapters.PaperTradingGatewayOptions>(),
                    liveFeed: sp.GetService<Interfaces.ILiveFeedAdapter>(),
                    costOptions: sp.GetService<PaperMatching.PaperTradingCostOptions>(),
                    securityIdentity: sp.GetService<ISecurityIdentityQueryService>() ?? securityMaster,
                    bondAnalytics: sp.GetService<Meridian.Contracts.FixedIncome.IBondAnalyticsService>(),
                    securityResolver: sp.GetService<ISecurityResolver>());
            }
            return ResolveBrokerageGateway(sp, brokerageConfig.Gateway);
        });

        // Register the DI-resolvable IOrderGateway: a read-only view in both modes. The contract
        // has no submit or cancel member, so order placement cannot bypass the OMS pre-trade gate
        // stack. In paper mode the view sits over the OMS's own paper IExecutionGateway.
        services.TryAddSingleton<IOrderGateway>(sp =>
        {
            var brokerageConfig = sp.GetRequiredService<BrokerageConfiguration>();

            if (!brokerageConfig.LiveExecutionEnabled
                || BrokerageOrderPlacementGate.ResolveExecutionMode(brokerageConfig) == ExecutionMode.Paper)
                return new OmsGovernedExecutionOrderGateway(sp.GetRequiredService<IExecutionGateway>());

            // Resolve the named brokerage gateway via keyed registration.
            return new BrokerageGatewayAdapter(
                ResolveBrokerageGateway(sp, brokerageConfig.Gateway), brokerageConfig);
        });

        // The pre-trade identity gate, observe-only unless configuration enforces it. Registered here so
        // no host can compose an OMS without it.
        services.TryAddSingleton<ISecurityMasterGate>(SecurityMasterGateFactory.Create);

        // Register the OMS with the resolved gateway. Both hosts compose it through the factory.
        services.TryAddSingleton<IOrderManager>(sp =>
            OrderManagementSystemFactory.Create(sp, OrderManagementSystemComposition.BrokerageExecution));

        services.TryAddSingleton<BrokerageExecutionReconciliationService>();
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IHostedService, OrderManagementHostedService>());

        return services;
    }

    /// <summary>
    /// Explicitly composes accepted execution fills into one caller-owned ledger scope.
    /// This registration deliberately requires an authoritative durable posting target and
    /// durable handoff store because brokerage execution cannot infer or fake an accounting book.
    /// An in-memory ledger is optional and is updated only as a projection after persistence.
    /// </summary>
    public static IServiceCollection AddTradeFillLedgerPosting(
        this IServiceCollection services,
        TradeFillLedgerPostingContext postingContext,
        Func<IServiceProvider, ITradeFillLedgerPostingTarget> postingTargetFactory,
        Func<IServiceProvider, ITradeFillPostingStore> postingStoreFactory,
        Func<IServiceProvider, ITradeFillHandoffFailureStore> handoffFailureStoreFactory,
        Func<IServiceProvider, Ledger.Ledger?>? projectionLedgerFactory = null,
        Action<TradeFillLedgerPostingOptions>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(postingContext);
        ArgumentNullException.ThrowIfNull(postingTargetFactory);
        ArgumentNullException.ThrowIfNull(postingStoreFactory);
        ArgumentNullException.ThrowIfNull(handoffFailureStoreFactory);

        postingContext = postingContext.Validate();
        var expectedScopeIdentity = TradeFillPostingScopeIdentity.FromContext(postingContext);
        var options = new TradeFillLedgerPostingOptions();
        configure?.Invoke(options);
        if (options.ChannelCapacity <= 0)
            throw new ArgumentOutOfRangeException(nameof(options.ChannelCapacity), "Trade-fill channel capacity must be positive.");
        if (options.DrainTimeout is { } drainTimeout
            && (drainTimeout <= TimeSpan.Zero || drainTimeout == Timeout.InfiniteTimeSpan))
        {
            throw new ArgumentOutOfRangeException(nameof(options.DrainTimeout), "Trade-fill drain timeout must be positive and finite.");
        }
        if (options.CancellationTimeout is { } cancellationTimeout
            && (cancellationTimeout <= TimeSpan.Zero || cancellationTimeout == Timeout.InfiniteTimeSpan))
        {
            throw new ArgumentOutOfRangeException(nameof(options.CancellationTimeout), "Trade-fill cancellation timeout must be positive and finite.");
        }
        if (services.Any(static descriptor =>
                descriptor.ServiceType == typeof(ITradeEventPublisher)
                || descriptor.ServiceType == typeof(ITradeFillPostingStore)
                || descriptor.ServiceType == typeof(ITradeFillLedgerPostingTarget)
                || descriptor.ServiceType == typeof(ITradeFillHandoffFailureStore)
                || descriptor.ServiceType == typeof(LedgerPostingConsumer)))
        {
            throw new InvalidOperationException(
                "A trade-fill publisher or posting store is already registered. Compose multiple ledger scopes explicitly instead of allowing one registration to shadow another.");
        }

        services.TryAddSingleton<TradeFillInvestigation>();
        services.AddSingleton<ITradeFillPostingStore>(sp =>
        {
            var store = postingStoreFactory(sp)
                ?? throw new InvalidOperationException("The trade-fill posting store factory returned null.");
            TradeFillPostingScopeIdentity storeScopeIdentity;
            try
            {
                storeScopeIdentity = store.ScopeIdentity.Validate();
            }
            catch
            {
                store.DisposeAsync().AsTask().GetAwaiter().GetResult();
                throw;
            }

            if (!storeScopeIdentity.IsExact || storeScopeIdentity != expectedScopeIdentity)
            {
                store.DisposeAsync().AsTask().GetAwaiter().GetResult();
                throw new InvalidOperationException(
                    $"Trade-fill posting store scope identity '{storeScopeIdentity}' does not match ledger scope identity '{expectedScopeIdentity}'.");
            }

            if (store is WalTradeFillPostingStore wal)
                sp.GetRequiredService<TradeFillInvestigation>().Attach(wal);
            return store;
        });
        services.AddSingleton<ITradeFillLedgerPostingTarget>(postingTargetFactory);
        services.AddSingleton<ITradeFillHandoffFailureStore>(sp =>
        {
            var store = handoffFailureStoreFactory(sp)
                ?? throw new InvalidOperationException("The trade-fill handoff-failure store factory returned null.");
            TradeFillPostingScopeIdentity storeScopeIdentity;
            try
            {
                storeScopeIdentity = store.ScopeIdentity.Validate();
            }
            catch
            {
                store.DisposeAsync().AsTask().GetAwaiter().GetResult();
                throw;
            }

            if (!storeScopeIdentity.IsExact || storeScopeIdentity != expectedScopeIdentity)
            {
                store.DisposeAsync().AsTask().GetAwaiter().GetResult();
                throw new InvalidOperationException(
                    $"Handoff-failure store scope identity '{storeScopeIdentity}' does not match ledger scope identity '{expectedScopeIdentity}'.");
            }

            if (store is AtomicTradeFillHandoffFailureStore failures)
                sp.GetRequiredService<TradeFillInvestigation>().Attach(failures);
            return store;
        });
        services.AddSingleton<LedgerPostingConsumer>(sp =>
        {
            var securityGate = sp.GetRequiredService<ISecurityValidationGateService>();

            return LedgerPostingConsumer.CreateWithAccountingAdapter(
                sp.GetRequiredService<ITradeFillLedgerPostingTarget>(),
                sp.GetRequiredService<ILogger<LedgerPostingConsumer>>(),
                sp.GetRequiredService<ITradeFillPostingStore>(),
                postingContext,
                requireCurrentAccountingEvidence: true,
                projectionLedger: projectionLedgerFactory?.Invoke(sp),
                channelCapacity: options.ChannelCapacity,
                securityValidationGate: securityGate,
                requireSecurityMasterPostingGate: true,
                drainTimeout: options.DrainTimeout,
                cancellationTimeout: options.CancellationTimeout,
                failedPostingRetryInterval: options.FailedPostingRetryInterval,
                automatedAccounting: postingContext.AccountingProtocolVersion == 2
                    ? sp.GetRequiredService<IAutomatedTradeFillAccountingService>() : null,
                lotEvidence: sp.GetService<ITradeFillLotEvidenceSource>(),
                ownerTenant: options.OwnerTenantSource is { } ownerTenant ? ct => ownerTenant(sp, ct) : null);
        });
        services.AddSingleton<ITradeEventPublisher>(sp =>
            sp.GetRequiredService<LedgerPostingConsumer>());
        services.AddSingleton<ITradeFillAccountingHandoffStatusSource>(sp =>
            new TradeFillAccountingHandoffStatusSource(
                sp.GetRequiredService<LedgerPostingConsumer>(),
                sp.GetRequiredService<ITradeFillPostingStore>(),
                sp.GetRequiredService<ITradeFillHandoffFailureStore>()));

        return services;
    }

    /// <summary>
    /// Registers a specific <see cref="IBrokerageGateway"/> implementation as a keyed named gateway.
    /// Use the same <paramref name="gatewayId"/> when configuring <see cref="BrokerageConfiguration.Gateway"/>.
    /// </summary>
    /// <typeparam name="TGateway">The concrete brokerage gateway type.</typeparam>
    /// <param name="services">The DI service collection.</param>
    /// <param name="gatewayId">
    /// The gateway identifier (e.g., "alpaca", "ib"). Must match the value of
    /// <see cref="BrokerageConfiguration.Gateway"/> when this gateway should be selected.
    /// </param>
    /// <returns>The service collection for chaining.</returns>
    public static IServiceCollection AddBrokerageGateway<TGateway>(
        this IServiceCollection services, string gatewayId)
        where TGateway : class, IBrokerageGateway
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(gatewayId);
        services.AddSingleton<TGateway>();
        services.AddKeyedSingleton<IBrokerageGateway>(gatewayId,
            (sp, _) => sp.GetRequiredService<TGateway>());
        return services;
    }

    /// <summary>
    /// Registers a factory-created <see cref="IBrokerageGateway"/> as a keyed named gateway.
    /// </summary>
    /// <param name="services">The DI service collection.</param>
    /// <param name="gatewayId">
    /// The gateway identifier (e.g., "alpaca", "ib"). Must match the value of
    /// <see cref="BrokerageConfiguration.Gateway"/> when this gateway should be selected.
    /// </param>
    /// <param name="factory">Factory function that creates the gateway.</param>
    /// <returns>The service collection for chaining.</returns>
    public static IServiceCollection AddBrokerageGateway(
        this IServiceCollection services,
        string gatewayId,
        Func<IServiceProvider, IBrokerageGateway> factory)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(gatewayId);
        ArgumentNullException.ThrowIfNull(factory);
        services.AddKeyedSingleton<IBrokerageGateway>(gatewayId, (sp, _) => factory(sp));
        return services;
    }

    private static IBrokerageGateway ResolveBrokerageGateway(IServiceProvider sp, string gatewayId)
    {
        // NOTE: We intentionally use GetRequiredKeyedService here rather than
        // GetServices<IBrokerageGateway>() to avoid instantiating every registered gateway.
        // Enumerating all registered gateways would construct each one, which can fail if
        // some gateways validate credentials or perform I/O in their constructors even when
        // they are not the selected gateway.
        var gateway = sp.GetKeyedService<IBrokerageGateway>(gatewayId);
        if (gateway is not null)
            return gateway;

        throw new InvalidOperationException(
            $"No brokerage gateway registered with key '{gatewayId}'. " +
            "Register gateways using AddBrokerageGateway<T>(gatewayId) before calling AddBrokerageExecution().");
    }
}

/// <summary>Runtime controls for the explicit fill-to-ledger consumer.</summary>
public sealed class TradeFillLedgerPostingOptions
{
    public int ChannelCapacity { get; set; } = 10_000;

    public TimeSpan? DrainTimeout { get; set; }

    public TimeSpan? CancellationTimeout { get; set; }

    /// <summary>
    /// First delay before a failed fill posting is retried in-process; it doubles up to fifteen
    /// minutes while the same fills keep failing. Null uses
    /// <see cref="LedgerPostingConsumer.DefaultFailedPostingRetryInterval"/>;
    /// <see cref="TimeSpan.Zero"/> restores restart-only replay.
    /// </summary>
    public TimeSpan? FailedPostingRetryInterval { get; set; }

    /// <summary>
    /// Reads the tenant that owns the posting ledger book, for stores that refuse a caller without
    /// one. Null, or a null result, posts without declaring a tenant.
    /// </summary>
    public Func<IServiceProvider, CancellationToken, Task<string?>>? OwnerTenantSource { get; set; }
}

/// <summary>Authoritative journal store for execution trade-fill postings.</summary>
public enum TradeFillLedgerStoreKind
{
    /// <summary>Governed Postgres ledger journal store.</summary>
    Postgres,

    /// <summary>File-backed, hash-chained journal under the data root; no database required.</summary>
    File
}

/// <summary>
/// Configuration-owned exact ledger scope for the production execution host. A period or book
/// rollover requires updated values and a host restart so retained fills can never cross scopes.
/// </summary>
public sealed class TradeFillLedgerPostingHostOptions
{
    public const string SectionKey = "Execution:TradeFillLedgerPosting";

    public bool Enabled { get; set; }

    /// <summary>
    /// Where accepted fills are journaled. <see cref="TradeFillLedgerStoreKind.Postgres"/> (the
    /// default) posts to the governed Postgres ledger. <see cref="TradeFillLedgerStoreKind.File"/>
    /// posts to a hash-chained, append-only journal under the data root and needs no database; it
    /// supports only the legacy journal-only protocol (no <see cref="CanonicalAccounting"/>).
    /// </summary>
    public TradeFillLedgerStoreKind Store { get; set; } = TradeFillLedgerStoreKind.Postgres;

    public Guid AggregateId { get; set; }

    public Guid PeriodId { get; set; }

    public Guid LedgerBookId { get; set; }

    public string AccountingPolicyId { get; set; } = "execution-trade-fill";

    public string AccountingPolicyVersion { get; set; } = "1";

    public long? ExpectedPeriodVersion { get; set; }

    /// <summary>Null retains the legacy journal-only scope. Set only after reviewed canonical opening-state cutover.</summary>
    public AutomatedTradeFillAccountingOptions? CanonicalAccounting { get; set; }

    /// <summary>
    /// Opening lots of the broker accounts whose fills should post. Used only when orders route to a
    /// broker; without it, broker fills are retained but stay pending because their cost is unknown.
    /// </summary>
    public BrokerFillLotOptions? BrokerLots { get; set; }

    public int ChannelCapacity { get; set; } = 10_000;

    public TimeSpan? DrainTimeout { get; set; }

    public TimeSpan? CancellationTimeout { get; set; }

    /// <inheritdoc cref="TradeFillLedgerPostingOptions.FailedPostingRetryInterval"/>
    public TimeSpan? FailedPostingRetryInterval { get; set; }

    public TradeFillLedgerPostingContext BuildContext()
    {
        if (!Enabled)
            throw new InvalidOperationException("Trade-fill ledger posting is not enabled.");
        if (AggregateId == Guid.Empty)
            throw new InvalidOperationException("Execution trade-fill posting requires AggregateId.");
        if (PeriodId == Guid.Empty)
            throw new InvalidOperationException("Execution trade-fill posting requires PeriodId.");
        if (LedgerBookId == Guid.Empty)
            throw new InvalidOperationException("Execution trade-fill posting requires LedgerBookId.");
        if (!ExpectedPeriodVersion.HasValue || ExpectedPeriodVersion.Value < 0)
            throw new InvalidOperationException(
                "Execution trade-fill posting requires the authoritative ExpectedPeriodVersion.");
        if (Store == TradeFillLedgerStoreKind.File && CanonicalAccounting is not null)
            throw new InvalidOperationException(
                $"{SectionKey}:Store=File supports only journal-only posting; CanonicalAccounting requires the Postgres ledger store.");

        return new TradeFillLedgerPostingContext(
            $"ledger-book/{LedgerBookId:D}/period/{PeriodId:D}/aggregate/{AggregateId:D}" + (CanonicalAccounting is null ? "" : "/v2"),
            AggregateId,
            PeriodId,
            LedgerBookId,
            AccountingPolicyId,
            AccountingPolicyVersion,
            ExpectedPeriodVersion,
            CanonicalAccounting is null ? 1 : 2).Validate();
    }
}
