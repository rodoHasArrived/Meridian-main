using FluentAssertions;
using Meridian.Contracts.SecurityMaster;
using Meridian.Core.Config;
using Meridian.Domain.Collectors;
using Meridian.Domain.Events;
using Meridian.Execution.Sdk;
using Meridian.Infrastructure;
using Meridian.Infrastructure.Adapters.AlphaVantage;
using Meridian.Infrastructure.Adapters.Core;
using Meridian.Infrastructure.Adapters.Core.SymbolResolution;
using Meridian.Infrastructure.Adapters.Edgar;
using Meridian.Infrastructure.Adapters.Finnhub;
using Meridian.Infrastructure.Adapters.Fred;
using Meridian.Infrastructure.Adapters.InteractiveBrokers;
using Meridian.Infrastructure.Adapters.NasdaqDataLink;
using Meridian.Infrastructure.Adapters.NYSE;
using Meridian.Infrastructure.Adapters.OpenFigi;
using Meridian.Infrastructure.Adapters.Polygon;
using Meridian.Infrastructure.Adapters.Robinhood;
using Meridian.Infrastructure.Adapters.Schwab;
using Meridian.Infrastructure.Adapters.SnapTrade;
using Meridian.Infrastructure.Adapters.Synthetic;
using Meridian.Infrastructure.Adapters.Tiingo;
using Meridian.Infrastructure.Adapters.TwelveData;
using Meridian.Infrastructure.Adapters.YahooFinance;
using Meridian.Infrastructure.DataSources;
using Meridian.Infrastructure.Contracts;
using Meridian.ProviderSdk;
using Meridian.Tests.TestHelpers;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using NSubstitute;
using ProviderCapabilityDescriptor = Meridian.Infrastructure.Adapters.Core.ProviderCapabilityDescriptor;

namespace Meridian.Tests.Providers;

/// <summary>
/// Guards the complete runtime provider inventory, implemented shared contracts, and reasoned exclusions.
/// </summary>
public sealed class ProviderCapabilityDescriptorCatalogTests
{
    private static readonly IReadOnlyDictionary<string, string> ExpectedProviderCapabilities =
        new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["alpaca"] = "streaming,historical,search,corporate-actions,options,brokerage",
            ["alphavantage"] = "historical,search,corporate-actions",
            ["edgar"] = "search",
            ["finnhub"] = "historical,search,corporate-actions",
            ["fred"] = "historical,search",
            ["ibkr"] = "streaming,historical,brokerage",
            ["nasdaq"] = "historical,search,corporate-actions",
            ["nyse"] = "streaming,data-source-compatibility",
            ["openfigi"] = "symbol-resolution",
            ["polygon"] = "streaming,historical,search,options",
            ["robinhood"] = "streaming,historical,search,options,brokerage",
            ["stooq"] = "historical",
            ["synthetic"] = "streaming,historical,search,options",
            ["tiingo"] = "historical,search,corporate-actions",
            ["twelvedata"] = "historical,search,corporate-actions",
            ["yahoo"] = "historical"
        };

    // A new folder must be audited explicitly; these reasons must survive catalog changes.
    private static readonly IReadOnlyDictionary<string, string> ExpectedExcludedFamilies =
        new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["Core"] = "Shared provider primitives",
            ["Declarative"] = "Configuration-defined provider instances",
            ["Failover"] = "Composite streaming orchestration",
            ["NasdaqTrader"] = "Reference-data Security Master ingest",
            ["Ecb"] = "Reference-rate publisher",
            ["NewYorkFed"] = "Reference-rate publisher",
            ["Plaid"] = "Plaid-specific Contracts ports",
            ["Schwab"] = "Read-only portfolio comparison",
            ["SnapTrade"] = "Read-only portfolio comparison",
            ["Templates"] = "scaffolds",
            ["TradeStation"] = "Mapper-only",
            ["Tradier"] = "Mapper-only"
        };

    [Fact]
    public void Built_in_descriptors_supply_explicit_factories_for_every_declared_runtime_capability()
    {
        foreach (var descriptor in ProviderCapabilityDescriptorCatalog.Descriptors)
        {
            var expectedOwner = descriptor.ProviderId is "fred" or "yahoo"
                ? ProviderCapabilityFactoryOwner.Module
                : ProviderCapabilityFactoryOwner.Descriptor;
            descriptor.FactoryOwner.Should().Be(expectedOwner,
                "FRED and Yahoo are the audited module-owned built-ins; all other built-ins retain descriptor ownership");
            (Type? Implementation, Delegate? Factory, string Capability)[] slots =
            [
                (descriptor.Streaming, descriptor.StreamingFactory, nameof(IMarketDataClient)),
                (descriptor.Historical, descriptor.HistoricalFactory, nameof(IHistoricalDataProvider)),
                (descriptor.Search, descriptor.SearchFactory, nameof(ISymbolSearchProvider)),
                (descriptor.CorporateActions, descriptor.CorporateActionsFactory, nameof(ICorporateActionProvider)),
                (descriptor.Options, descriptor.OptionsFactory, nameof(IOptionsChainProvider)),
                (descriptor.Brokerage, descriptor.BrokerageFactory, nameof(IBrokerageGateway))
            ];

            foreach (var slot in slots.Where(slot => slot.Implementation is not null))
                slot.Factory.Should().NotBeNull(
                    $"{descriptor.ProviderId} must explicitly own the factory for its declared {slot.Capability}");

            descriptor.Registrations().Should().HaveCount(expectedOwner == ProviderCapabilityFactoryOwner.Descriptor
                ? slots.Count(slot => slot.Implementation is not null)
                : 0, "module inventory must not publish a descriptor fallback factory");
        }
    }

    [Fact]
    public void Fred_module_owns_late_gated_factories_for_its_complete_declared_contract_inventory()
    {
        var descriptor = ProviderCapabilityDescriptorCatalog.Descriptors.Single(value => value.ProviderId == "fred");
        descriptor.Should().BeSameAs(FredProviderModule.Descriptor);
        descriptor.FactoryOwner.Should().Be(ProviderCapabilityFactoryOwner.Module);
        descriptor.Historical.Should().Be(typeof(FredHistoricalDataProvider));
        descriptor.Search.Should().Be(typeof(FredSymbolSearchProvider));
        descriptor.Registrations().Should().BeEmpty("hosted construction requires successful module registration");
        var module = new FredProviderModule();
        module.Should().BeAssignableTo<IProviderModuleCapabilityAvailability>();
        var services = new ServiceCollection();

        module.Register(services, new DataSourceRegistry());

        descriptor.Historical.Should().BeAssignableTo<ISecurityRateObservationProvider>(
            "typed rates are another view of the historical adapter, not a third independently constructed adapter");
        services.Should().HaveCount(3);
        descriptor.Implementations().Should().BeEquivalentTo(
            [typeof(FredHistoricalDataProvider), typeof(FredSymbolSearchProvider)],
            "the rates bridge reuses historical ingestion without adding a descriptor fallback capability");
        services.Select(service => service.ServiceType).Should().BeEquivalentTo(
            descriptor.Implementations().Append(typeof(ISecurityRateObservationProvider)),
            "historical and search own their factories, while typed rates reuse the gated historical singleton");
        services.Should().OnlyContain(service => service.Lifetime == ServiceLifetime.Singleton
            && service.ImplementationFactory != null,
            "the module must own concrete factory construction and container lifetime");

        var credentials = Substitute.For<ICredentialContext>();
        credentials.Get("FRED_API_KEY").Returns("synthetic-factory-key");
        var resolver = Substitute.For<IProviderCredentialResolver>();
        var credentialReads = 0;
        resolver.CreateContext(Arg.Any<Type>(), Arg.Any<IReadOnlyDictionary<string, string?>?>())
            .Returns(_ => { credentialReads++; return credentials; });
        var configured = new AppConfig(Backfill: new BackfillConfig(Providers:
            new BackfillProvidersConfig(Fred: new FredConfig(Enabled: true))));
        var factoryConstructions = 0;
        services.AddSingleton<ProviderFactory>(_ =>
        {
            factoryConstructions++;
            return new ProviderFactory(configured, resolver);
        });
        using var provider = services.BuildServiceProvider();
        factoryConstructions.Should().Be(0, "registration and container creation must leave factories lazy");
        credentialReads.Should().Be(0, "registration and building the container cannot eagerly read credentials");
        var typed = provider.GetRequiredService<ISecurityRateObservationProvider>();
        typed.Should().BeSameAs(provider.GetRequiredService<FredHistoricalDataProvider>());
        provider.GetRequiredService<ISecurityRateObservationProvider>().Should().BeSameAs(typed);
        credentialReads.Should().Be(1, "both contracts must share the single late-gated factory and container lifetime");
        var search = provider.GetRequiredService<FredSymbolSearchProvider>();
        provider.GetRequiredService<FredSymbolSearchProvider>().Should().BeSameAs(search);
        factoryConstructions.Should().Be(1);
        credentialReads.Should().Be(2, "historical and search each resolve credentials once for their singleton");

        var disabledServices = new ServiceCollection();
        module.Register(disabledServices, new DataSourceRegistry());
        disabledServices.AddSingleton(new ProviderFactory(new AppConfig(Backfill: new BackfillConfig(Providers:
            new BackfillProvidersConfig(Fred: new FredConfig(Enabled: false)))), resolver));
        using var disabled = disabledServices.BuildServiceProvider();
        Action resolveTyped = () => disabled.GetRequiredService<ISecurityRateObservationProvider>();
        resolveTyped.Should().Throw<InvalidOperationException>().WithMessage("*no configured historical capability*");
        credentialReads.Should().Be(2, "the typed alias cannot bypass the historical opt-in gate to read credentials");
    }

    [Fact]
    public void Fred_typed_rate_alias_reuses_an_explicitly_registered_historical_instance()
    {
        var services = new ServiceCollection();
        new FredProviderModule().Register(services, new DataSourceRegistry());
        var observedRates = services.Single(service => service.ServiceType == typeof(ISecurityRateObservationProvider));
        using var client = new HttpClient();
        using var historical = new FredHistoricalDataProvider("synthetic-key", client);
        services.AddSingleton(historical);
        using var provider = services.BuildServiceProvider();
        observedRates.ImplementationFactory!(provider).Should().BeSameAs(historical,
            "rate observations must reuse the module's existing historical singleton, never construct a parallel adapter");
        provider.GetRequiredService<ISecurityRateObservationProvider>().Should().BeSameAs(historical,
            "rate observations must reuse the same late-gated historical implementation");
    }

    [Fact]
    public void Fred_typed_rate_alias_reuses_the_late_configured_historical_singleton()
    {
        var module = new FredProviderModule();
        var resolver = new DeferredFredCredentialResolver();
        var services = new ServiceCollection();
        module.Register(services, new DataSourceRegistry());
        services.AddSingleton(_ => new ProviderFactory(FredConfigForCatalogTest(), resolver));
        using var provider = services.BuildServiceProvider();

        resolver.CallCount.Should().Be(0, "neither registration nor container construction may resolve credentials or create an adapter");
        resolver.HasKey = true;

        var rates = provider.GetRequiredService<ISecurityRateObservationProvider>();
        rates.Should().BeSameAs(provider.GetRequiredService<FredHistoricalDataProvider>(),
            "typed observations must use the historical factory's gate and container-owned instance");
        provider.GetRequiredService<ISecurityRateObservationProvider>().Should().BeSameAs(rates);
        provider.GetRequiredService<FredSymbolSearchProvider>().Should().NotBeNull();
        resolver.CallCount.Should().Be(2, "the historical and search factories each read the final resolver once, while the alias creates no adapter");
    }

    [Theory]
    [InlineData(false, true, true)]
    [InlineData(true, false, true)]
    [InlineData(true, true, false)]
    public void Fred_typed_rate_alias_cannot_bypass_family_backfill_or_credential_gates(
        bool familyEnabled, bool backfillEnabled, bool hasKey)
    {
        var module = new FredProviderModule();
        var resolver = new DeferredFredCredentialResolver { HasKey = hasKey };
        var services = new ServiceCollection();
        module.Register(services, new DataSourceRegistry());
        services.AddSingleton(_ => new ProviderFactory(FredConfigForCatalogTest(familyEnabled, backfillEnabled), resolver));
        using var provider = services.BuildServiceProvider();
        resolver.CallCount.Should().Be(0);

        var resolveRate = () => provider.GetRequiredService<ISecurityRateObservationProvider>();
        var resolveHistorical = () => provider.GetRequiredService<FredHistoricalDataProvider>();
        var resolveSearch = () => provider.GetRequiredService<FredSymbolSearchProvider>();
        resolveRate.Should().Throw<InvalidOperationException>().WithMessage("*no configured historical capability*");
        resolveHistorical.Should().Throw<InvalidOperationException>().WithMessage("*no configured historical capability*");
        resolveSearch.Should().Throw<InvalidOperationException>().WithMessage("*no configured symbol-search capability*");
    }

    [Fact]
    public void Yahoo_module_owns_the_late_gated_factory_for_its_complete_declared_contract_inventory()
    {
        var descriptor = ProviderCapabilityDescriptorCatalog.Descriptors.Single(value => value.ProviderId == "yahoo");
        descriptor.Should().BeSameAs(YahooFinanceProviderModule.Descriptor);
        descriptor.FactoryOwner.Should().Be(ProviderCapabilityFactoryOwner.Module);
        descriptor.Historical.Should().Be(typeof(YahooFinanceHistoricalDataProvider));
        descriptor.Registrations().Should().BeEmpty("hosted construction requires successful module registration");
        var module = new YahooFinanceProviderModule();
        module.Should().BeAssignableTo<IProviderModuleCapabilityAvailability>();
        var services = new ServiceCollection();

        module.Register(services, new DataSourceRegistry());

        services.Should().ContainSingle();
        services.Select(service => service.ServiceType).Should().BeEquivalentTo(descriptor.Implementations(),
            "the historical implementation must have a module-owned factory");
        services.Should().OnlyContain(service => service.Lifetime == ServiceLifetime.Singleton
            && service.ImplementationFactory != null,
            "the module must own concrete factory construction and container lifetime");
    }

    [Fact]
    public void Fred_rate_bridge_preserves_the_historical_configuration_gate()
    {
        var services = new ServiceCollection();
        new FredProviderModule().Register(services, new DataSourceRegistry());
        services.AddSingleton(new ProviderFactory(new AppConfig(Backfill: new BackfillConfig(
            Providers: new BackfillProvidersConfig(Fred: new FredConfig(Enabled: false, ApiKey: "synthetic-fred-key")))),
            new EnvironmentCredentialResolver()));
        using var provider = services.BuildServiceProvider();

        var resolveRates = () => provider.GetRequiredService<ISecurityRateObservationProvider>();
        resolveRates.Should().Throw<InvalidOperationException>()
            .WithMessage("*no configured historical capability*");
        FredProviderModule.Descriptor.Registrations().Should().BeEmpty(
            "a disabled module-owned historical capability cannot be recreated through descriptor fallback");
    }

    [Fact]
    public void Descriptor_owned_capability_without_a_factory_cannot_become_a_runtime_registration()
    {
        var descriptor = new ProviderCapabilityDescriptor("unconfigured", Streaming: typeof(SyntheticMarketDataClient));

        descriptor.HasStreaming.Should().BeTrue();
        var registrations = () => descriptor.Registrations().ToArray();

        registrations.Should().Throw<InvalidOperationException>()
            .WithMessage("*unconfigured*IMarketDataClient*factory*module ownership*");
    }

    [Fact]
    public void Module_owned_capability_is_inventory_until_module_discovery_supplies_its_factory()
    {
        var descriptor = new ProviderCapabilityDescriptor(
            "module-streaming", Streaming: typeof(SyntheticMarketDataClient),
            FactoryOwner: ProviderCapabilityFactoryOwner.Module);

        descriptor.HasStreaming.Should().BeTrue();
        descriptor.Implementations().Should().Equal(typeof(SyntheticMarketDataClient));
        descriptor.Registrations().Should().BeEmpty(
            "module-owned metadata cannot implicitly construct an adapter outside the configured module");
    }

    [Fact]
    public void Descriptors_match_expected_provider_inventory_and_capabilities()
    {
        var providerIds = ProviderCapabilityDescriptorCatalog.Descriptors
            .Select(static descriptor => descriptor.ProviderId)
            .ToArray();
        providerIds.Should().OnlyHaveUniqueItems(static providerId => providerId.ToUpperInvariant(),
            "provider identifiers are case-insensitive");
        providerIds.Should().BeEquivalentTo(ExpectedProviderCapabilities.Keys,
            "missing providers must fail even when their folders are moved to the exclusion list");

        foreach (var (providerId, capabilities) in ExpectedProviderCapabilities)
        {
            var descriptor = ProviderCapabilityDescriptorCatalog.Descriptors
                .Single(descriptor => descriptor.ProviderId == providerId);
            GetCapabilityInventory(descriptor).Should().Be(capabilities,
                "provider '{0}' must expose its complete audited shared-contract inventory", providerId);
        }
    }

    [Fact]
    public void Descriptors_match_implemented_interfaces()
    {
        foreach (var descriptor in ProviderCapabilityDescriptorCatalog.Descriptors)
        {
            if (descriptor.Streaming is not null)
            {
                descriptor.Streaming.Should().BeAssignableTo<IMarketDataClient>();
            }

            if (descriptor.Historical is not null)
            {
                descriptor.Historical.Should().BeAssignableTo<IHistoricalDataProvider>();
            }

            if (descriptor.Search is not null)
            {
                descriptor.Search.Should().BeAssignableTo<ISymbolSearchProvider>();
            }

            if (descriptor.CorporateActions is not null)
            {
                descriptor.CorporateActions.Should().BeAssignableTo<ICorporateActionProvider>();
            }

            if (descriptor.Options is not null)
            {
                descriptor.Options.Should().BeAssignableTo<IOptionsChainProvider>();
            }

            if (descriptor.Brokerage is not null)
            {
                descriptor.Brokerage.Should().BeAssignableTo<IBrokerageGateway>();
            }

            if (descriptor.SymbolResolver is not null)
            {
                descriptor.SymbolResolver.Should().BeAssignableTo<ISymbolResolver>();
            }

            if (descriptor.CompatibilityDataSource is not null)
            {
                descriptor.CompatibilityDataSource.Should().BeAssignableTo<IDataSource>();
            }
        }
    }

    [Fact]
    public void Descriptors_and_exclusions_cover_every_direct_adapter_folder()
    {
        DirectoryInfo? repository = new(AppContext.BaseDirectory);
        while (repository is not null && !Directory.Exists(Path.Combine(repository.FullName, "src", "Meridian.Infrastructure", "Adapters")))
            repository = repository.Parent;
        repository.Should().NotBeNull("source inventory validation requires the repository checkout");
        var adapterRoot = Path.Combine(repository!.FullName, "src", "Meridian.Infrastructure", "Adapters");
        var actualFolders = Directory.GetDirectories(adapterRoot).Select(Path.GetFileName).ToArray();
        var declaredFolders = ProviderCapabilityDescriptorCatalog.Descriptors
            .SelectMany(static descriptor => descriptor.Implementations())
            .Select(GetAdapterFolder)
            .Distinct(StringComparer.Ordinal)
            .Concat(ProviderCapabilityDescriptorCatalog.ExcludedAdapterFamilies.Select(static exclusion => exclusion.FolderName))
            .ToArray();
        declaredFolders.Should().OnlyHaveUniqueItems("a family must be either catalogued or explicitly excluded");
        declaredFolders.Should().BeEquivalentTo(actualFolders,
            "adding or removing a source adapter family must update the audited inventory");
        ProviderCapabilityDescriptorCatalog.ExcludedAdapterFamilies.Should().OnlyContain(
            static exclusion => !string.IsNullOrWhiteSpace(exclusion.Reason),
            "every non-provider adapter folder must retain an explicit exclusion reason");

        ProviderCapabilityDescriptorCatalog.ExcludedAdapterFamilies
            .Select(static exclusion => exclusion.FolderName)
            .Should().BeEquivalentTo(ExpectedExcludedFamilies.Keys);
        foreach (var exclusion in ProviderCapabilityDescriptorCatalog.ExcludedAdapterFamilies)
        {
            exclusion.Reason.Should().Contain(ExpectedExcludedFamilies[exclusion.FolderName]);
        }
    }

    [Theory]
    [InlineData(typeof(SchwabSnapshotReader))]
    [InlineData(typeof(SnapTradeSnapshotReader))]
    [InlineData(typeof(ClientPortalSnapshotReader))]
    public void Comparison_readers_have_no_order_activity_or_live_readiness_contract(Type reader)
    {
        typeof(IBrokerageAccountCatalog).IsAssignableFrom(reader).Should().BeTrue();
        typeof(IBrokeragePortfolioSync).IsAssignableFrom(reader).Should().BeTrue();
        typeof(IBrokerageActivitySync).IsAssignableFrom(reader).Should().BeFalse();
        typeof(IBrokerageGateway).IsAssignableFrom(reader).Should().BeFalse();
        typeof(IBrokerageReadinessSource).IsAssignableFrom(reader).Should().BeFalse();
    }

    [Fact]
    public void Descriptors_cover_shared_contracts_implemented_by_every_runtime_family()
    {
        (Type Contract, Func<ProviderCapabilityDescriptor, Type?> Implementation)[] capabilities =
        [
            (typeof(IMarketDataClient), static descriptor => descriptor.Streaming),
            (typeof(IHistoricalDataProvider), static descriptor => descriptor.Historical),
            (typeof(ISymbolSearchProvider), static descriptor => descriptor.Search),
            (typeof(ICorporateActionProvider), static descriptor => descriptor.CorporateActions),
            (typeof(IOptionsChainProvider), static descriptor => descriptor.Options),
            (typeof(IBrokerageGateway), static descriptor => descriptor.Brokerage),
            (typeof(ISymbolResolver), static descriptor => descriptor.SymbolResolver),
            (typeof(IDataSource), static descriptor => descriptor.CompatibilityDataSource)
        ];
        var runtimeFamilies = typeof(ProviderCapabilityDescriptorCatalog).Assembly.GetTypes()
            .Where(static type => type.IsClass && !type.IsAbstract && type.IsPublic &&
                type.Namespace?.StartsWith("Meridian.Infrastructure.Adapters.", StringComparison.Ordinal) == true)
            .Where(type => !ExpectedExcludedFamilies.ContainsKey(GetAdapterFolder(type)))
            .GroupBy(GetAdapterFolder);

        foreach (var family in runtimeFamilies)
        {
            var descriptor = ProviderCapabilityDescriptorCatalog.Descriptors.Should().ContainSingle(
                descriptor => descriptor.Implementations().Any(type => GetAdapterFolder(type) == family.Key),
                "runtime adapter family '{0}' must have a descriptor", family.Key).Which;

            foreach (var (contract, implementation) in capabilities)
            {
                var implementingTypes = family.Where(contract.IsAssignableFrom).ToArray();
                if (implementingTypes.Length == 0)
                    continue;

                implementation(descriptor).Should().NotBeNull(
                    "family '{0}' implements {1} through {2}", family.Key, contract.Name,
                    string.Join(", ", implementingTypes.Select(static type => type.Name)));
                implementingTypes.Should().Contain(implementation(descriptor),
                    "the descriptor must select an implementation from its own adapter family");
            }
        }
    }

    [Fact]
    public void Newly_catalogued_provider_families_expose_every_implemented_shared_capability()
    {
        var descriptors = ProviderCapabilityDescriptorCatalog.Descriptors
            .ToDictionary(static descriptor => descriptor.ProviderId, StringComparer.OrdinalIgnoreCase);

        var synthetic = descriptors["synthetic"];
        synthetic.Streaming.Should().Be(typeof(SyntheticMarketDataClient));
        synthetic.Historical.Should().Be(typeof(SyntheticHistoricalDataProvider));
        synthetic.Search.Should().Be(typeof(SyntheticMarketDataClient));
        synthetic.Options.Should().Be(typeof(SyntheticOptionsChainProvider));
        synthetic.CorporateActions.Should().BeNull(
            "SyntheticHistoricalDataProvider exposes historical corporate-action evidence, not ICorporateActionProvider");
        synthetic.Brokerage.Should().BeNull();

        var polygon = descriptors["polygon"];
        polygon.Streaming.Should().Be(typeof(PolygonMarketDataClient));
        polygon.Historical.Should().Be(typeof(PolygonHistoricalDataProvider));
        polygon.Search.Should().Be(typeof(PolygonSymbolSearchProvider));
        polygon.Options.Should().Be(typeof(PolygonOptionsChainProvider));
        polygon.CorporateActions.Should().BeNull();
        polygon.ExplicitExclusions.Should().ContainSingle(exclusion =>
            exclusion.Capability == nameof(ICorporateActionProvider) &&
            exclusion.Reason.Contains(nameof(PolygonCorporateActionFetcher), StringComparison.Ordinal));
        typeof(PolygonCorporateActionFetcher).Should().BeAssignableTo<IHostedService>();
        typeof(PolygonCorporateActionFetcher).Should().NotBeAssignableTo<ICorporateActionProvider>();

        var nyse = descriptors["nyse"];
        nyse.Streaming.Should().Be(typeof(NyseMarketDataClient));
        nyse.CompatibilityDataSource.Should().Be(typeof(NYSEDataSource));
        nyse.Historical.Should().BeNull(
            "NYSE historical access remains on its IDataSource compatibility adapter rather than IHistoricalDataProvider");
        nyse.CompatibilityDataSource.Should().BeAssignableTo<IHistoricalDataSource>();
        nyse.CompatibilityDataSource.Should().BeAssignableTo<IRealtimeDataSource>();
        nyse.ExplicitExclusions.Should().ContainSingle(exclusion =>
            exclusion.Capability == nameof(IHistoricalDataProvider) &&
            exclusion.Reason.Contains(nameof(IHistoricalDataSource), StringComparison.Ordinal));

        var openFigi = descriptors["openfigi"];
        openFigi.SymbolResolver.Should().Be(typeof(OpenFigiSymbolResolver));
        openFigi.Search.Should().BeNull("ISymbolResolver.SearchAsync is not the ISymbolSearchProvider contract");
        openFigi.ExplicitExclusions.Should().ContainSingle(exclusion =>
            exclusion.Capability == nameof(ISymbolSearchProvider) &&
            exclusion.Reason.Contains(nameof(ISymbolResolver), StringComparison.Ordinal));
        openFigi.Implementations().Should().Equal(typeof(OpenFigiSymbolResolver));
    }

    [Fact]
    public void Scenario_RuntimeCapabilityDrift_SupportedRuntimeProvidersExposeImplementedDescriptors()
    {
        var descriptorsById = ProviderCapabilityDescriptorCatalog.Descriptors
            .ToDictionary(static descriptor => descriptor.ProviderId, StringComparer.OrdinalIgnoreCase);

        descriptorsById.Keys.Should().Contain("robinhood");
        var robinhood = descriptorsById["robinhood"];
        robinhood.Streaming.Should().Be(typeof(RobinhoodMarketDataClient));
        robinhood.Historical.Should().Be(typeof(RobinhoodHistoricalDataProvider));
        robinhood.Search.Should().Be(typeof(RobinhoodSymbolSearchProvider));
        robinhood.Options.Should().Be(typeof(RobinhoodOptionsChainProvider));
        robinhood.Brokerage.Should().Be(typeof(RobinhoodBrokerageGateway));
        robinhood.CorporateActions.Should().BeNull(
            "Robinhood has no dedicated ICorporateActionProvider implementation in the runtime catalog");

        var ibkr = descriptorsById["ibkr"];
        ibkr.Streaming.Should().Be(typeof(IBMarketDataClient));
        ibkr.Historical.Should().Be(typeof(IBHistoricalDataProvider));
        ibkr.Brokerage.Should().Be(typeof(IBBrokerageGateway));
        ibkr.ExecutionMode.Should().Be(IBProviderCapabilityExecutionMode.SimulationWhenVendorSdkUnavailable);

        descriptorsById.Keys.Should().Contain("edgar");
        var edgar = descriptorsById["edgar"];
        edgar.Search.Should().Be(typeof(EdgarSymbolSearchProvider));
        edgar.Streaming.Should().BeNull();
        edgar.Historical.Should().BeNull();
        edgar.Options.Should().BeNull();
        edgar.Brokerage.Should().BeNull();
        edgar.CorporateActions.Should().BeNull(
            "EDGAR corporate-action support is routed through Security Master/reference-data workflows, not an ICorporateActionProvider implementation");
        edgar.ExplicitExclusions.Should().ContainSingle(exclusion =>
            exclusion.Capability == nameof(ICorporateActionProvider) &&
            exclusion.Reason.Contains(nameof(EdgarSecurityMasterIngestProvider), StringComparison.Ordinal));

        descriptorsById.Keys.Should().NotContain("ib",
            "the IB family uses one provider identifier across streaming, historical, and brokerage capabilities");
    }

    [Fact]
    public void Scenario_BrokerageExperimentGate_MapperOnlyBrokersDoNotAdvertiseRuntimeDescriptors()
    {
        string[] mapperOnlyBrokerageProviderIds =
        [
            "tradier",
            "tradestation"
        ];

        var descriptorsById = ProviderCapabilityDescriptorCatalog.Descriptors
            .ToDictionary(static descriptor => descriptor.ProviderId, StringComparer.OrdinalIgnoreCase);
        var descriptorImplementations = ProviderCapabilityDescriptorCatalog.Descriptors
            .SelectMany(static descriptor => descriptor.Implementations())
            .Select(static implementation => implementation.FullName ?? implementation.Name)
            .ToArray();

        descriptorsById.Keys.Should().NotContain(mapperOnlyBrokerageProviderIds,
            "mapper-only brokerage assets must not become runtime provider capabilities without concrete adapters and lifecycle evidence");
        descriptorImplementations.Should().NotContain(
            implementation => implementation.Contains(".Adapters.Tradier.", StringComparison.OrdinalIgnoreCase) ||
                              implementation.Contains(".Adapters.TradeStation.", StringComparison.OrdinalIgnoreCase),
            "mapper-only brokerage assets must not enter the capability descriptor catalog until they implement shared runtime provider contracts");
    }

    [Fact]
    public void Scenario_RuntimeCapabilityDrift_FreeTierBackfillProvidersRemainFailClosed()
    {
        string[] inventoryOnlyBackfillProviders =
        [
            "fred",
            "stooq",
            "yahoo"
        ];

        var descriptorsById = ProviderCapabilityDescriptorCatalog.Descriptors
            .ToDictionary(static descriptor => descriptor.ProviderId, StringComparer.OrdinalIgnoreCase);

        descriptorsById.Keys.Should().Contain(inventoryOnlyBackfillProviders);

        foreach (var providerId in inventoryOnlyBackfillProviders)
        {
            descriptorsById[providerId].Streaming.Should().BeNull(
                "inventory/backfill provider '{0}' must not advertise streaming readiness without a dedicated provider implementation and evidence",
                providerId);
            descriptorsById[providerId].CorporateActions.Should().BeNull(
                "inventory/backfill provider '{0}' must not advertise corporate-action readiness without a dedicated provider implementation and evidence",
                providerId);
            descriptorsById[providerId].Brokerage.Should().BeNull(
                "inventory/backfill provider '{0}' must not advertise brokerage readiness without a dedicated provider implementation and evidence",
                providerId);
        }

        var finnhub = descriptorsById["finnhub"];
        finnhub.Historical.Should().Be(typeof(FinnhubHistoricalDataProvider));
        finnhub.Search.Should().Be(typeof(FinnhubSymbolSearchProvider));
        finnhub.CorporateActions.Should().Be(typeof(FinnhubCorporateActionProvider));
        finnhub.Streaming.Should().BeNull(
            "Finnhub has no dedicated streaming provider implementation in the runtime catalog");
        finnhub.Brokerage.Should().BeNull(
            "Finnhub is a data provider and must not advertise brokerage readiness");

        var tiingo = descriptorsById["tiingo"];
        tiingo.Historical.Should().Be(typeof(TiingoHistoricalDataProvider));
        tiingo.Search.Should().Be(typeof(TiingoSymbolSearchProvider));
        tiingo.CorporateActions.Should().Be(typeof(TiingoCorporateActionProvider));
        tiingo.Streaming.Should().BeNull(
            "Tiingo has no dedicated streaming provider implementation in the runtime catalog");
        tiingo.Brokerage.Should().BeNull(
            "Tiingo is a data provider and must not advertise brokerage readiness");

        var alphaVantage = descriptorsById["alphavantage"];
        alphaVantage.Historical.Should().Be(typeof(AlphaVantageHistoricalDataProvider));
        alphaVantage.Search.Should().Be(typeof(AlphaVantageSymbolSearchProvider));
        alphaVantage.CorporateActions.Should().Be(typeof(AlphaVantageCorporateActionProvider));
        alphaVantage.Streaming.Should().BeNull(
            "Alpha Vantage has no dedicated streaming provider implementation in the runtime catalog");
        alphaVantage.Brokerage.Should().BeNull(
            "Alpha Vantage is a data provider and must not advertise brokerage readiness");

        var nasdaq = descriptorsById["nasdaq"];
        nasdaq.Historical.Should().Be(typeof(NasdaqDataLinkHistoricalDataProvider));
        nasdaq.Search.Should().Be(typeof(NasdaqDataLinkSymbolSearchProvider));
        nasdaq.CorporateActions.Should().Be(typeof(NasdaqDataLinkCorporateActionProvider));
        nasdaq.Streaming.Should().BeNull(
            "Nasdaq Data Link has no dedicated streaming provider implementation in the runtime catalog");
        nasdaq.Brokerage.Should().BeNull(
            "Nasdaq Data Link is a data provider and must not advertise brokerage readiness");

        var fred = descriptorsById["fred"];
        fred.Historical.Should().Be(typeof(FredHistoricalDataProvider));
        fred.Search.Should().Be(typeof(FredSymbolSearchProvider));
        fred.Streaming.Should().BeNull(
            "FRED has no dedicated streaming provider implementation in the runtime catalog");
        fred.CorporateActions.Should().BeNull(
            "FRED economic-series search is reference discovery, not corporate-action readiness");
        fred.Brokerage.Should().BeNull(
            "FRED is a research data provider and must not advertise brokerage readiness");

        var twelveData = descriptorsById["twelvedata"];
        twelveData.Historical.Should().Be(typeof(TwelveDataHistoricalDataProvider));
        twelveData.Search.Should().Be(typeof(TwelveDataSymbolSearchProvider));
        twelveData.CorporateActions.Should().Be(typeof(TwelveDataCorporateActionProvider));
        twelveData.Streaming.Should().BeNull(
            "Twelve Data has no dedicated streaming provider implementation in the runtime catalog");
        twelveData.Brokerage.Should().BeNull(
            "Twelve Data is a data provider and must not advertise brokerage readiness");
    }

    [Fact]
    public void Scenario_UnsupportedYahooStreaming_RuntimeCatalogKeepsHistoricalFallbackOnly()
    {
        var descriptorsById = ProviderCapabilityDescriptorCatalog.Descriptors
            .ToDictionary(static descriptor => descriptor.ProviderId, StringComparer.OrdinalIgnoreCase);

        descriptorsById.Keys.Should().Contain("yahoo");
        var yahoo = descriptorsById["yahoo"];
        yahoo.Historical.Should().Be(typeof(YahooFinanceHistoricalDataProvider));
        yahoo.Streaming.Should().BeNull(
            "Yahoo Finance has no dedicated IMarketDataClient implementation or reconnect/runtime evidence");
        yahoo.Search.Should().BeNull(
            "Yahoo Finance is not a symbol-search provider in the runtime catalog");
        yahoo.CorporateActions.Should().BeNull(
            "Yahoo adjusted-bar event extraction is historical evidence, not a registered ICorporateActionProvider");
        yahoo.Brokerage.Should().BeNull(
            "Yahoo Finance is a data fallback and must never advertise brokerage readiness");
    }

    private static AppConfig FredConfigForCatalogTest(bool familyEnabled = true, bool backfillEnabled = true)
        => new(Backfill: new BackfillConfig(Providers: new BackfillProvidersConfig(Fred: new FredConfig(Enabled: backfillEnabled))),
            ProviderModules: new ProviderModulesConfig(new()
            {
                ["fred"] = new(Enabled: familyEnabled)
            }));

    private sealed class DeferredFredCredentialResolver : IProviderCredentialResolver, ICredentialContext
    {
        public bool HasKey { get; set; }
        public int CallCount { get; private set; }
        public bool IsAuthoritative => true;

        public ICredentialContext CreateContext(Type providerType, IReadOnlyDictionary<string, string?>? configuredValues = null)
        {
            CallCount++;
            return this;
        }

        public string? Get(string name) => HasKey && name == "FRED_API_KEY" ? "synthetic-fred-key" : null;
        public bool IsConfigured(string name) => Get(name) is not null;
    }

    private static string GetAdapterFolder(Type implementation)
        => implementation.Namespace!["Meridian.Infrastructure.Adapters.".Length..].Split('.')[0];

    private static string GetCapabilityInventory(ProviderCapabilityDescriptor descriptor)
    {
        var capabilities = new List<string>();
        if (descriptor.HasStreaming)
            capabilities.Add("streaming");
        if (descriptor.HasHistorical)
            capabilities.Add("historical");
        if (descriptor.HasSearch)
            capabilities.Add("search");
        if (descriptor.HasCorporateActions)
            capabilities.Add("corporate-actions");
        if (descriptor.HasOptions)
            capabilities.Add("options");
        if (descriptor.HasBrokerage)
            capabilities.Add("brokerage");
        if (descriptor.HasSymbolResolver)
            capabilities.Add("symbol-resolution");
        if (descriptor.HasCompatibilityDataSource)
            capabilities.Add("data-source-compatibility");
        return string.Join(',', capabilities);
    }

}
