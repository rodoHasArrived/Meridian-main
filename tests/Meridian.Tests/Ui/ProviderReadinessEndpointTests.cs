using System.Net;
using System.Net.Http.Json;
using System.Net.WebSockets;
using System.Threading.RateLimiting;
using FluentAssertions;
using Meridian.Core.Config;
using Meridian.Application.Config.Credentials;
using Meridian.DataIntegration.Credentials;
using Meridian.DataIntegration.Monitoring;
using Meridian.Contracts.Api;
using Meridian.Identity.Auth;
using Meridian.Contracts.Configuration;
using Meridian.Contracts.Plaid;
using Meridian.Infrastructure.Adapters.Alpaca;
using Meridian.Infrastructure.Adapters.Core;
using Meridian.Infrastructure;
using Meridian.Infrastructure.Resilience;
using Meridian.Ui.Shared.Endpoints;
using Meridian.Ui.Shared.Services;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Xunit;

namespace Meridian.Tests.Ui;

public sealed class ProviderReadinessEndpointTests
{
    [Theory]
    [InlineData("alpaca-options-stream", MarketDataAssetClass.Options, "opra", "EquityOption", true)]
    [InlineData("alpaca-options-stream", MarketDataAssetClass.Options, "opra", "EquityOption", false)]
    [InlineData("alpaca-crypto-stream", MarketDataAssetClass.Crypto, "us", "Crypto", true)]
    [InlineData("alpaca-crypto-stream", MarketDataAssetClass.Crypto, "us", "Crypto", false)]
    public async Task InstrumentAvailability_ReadsTheIndependentAlpacaSocketWhenEquitiesAreDown(
        string id, MarketDataAssetClass asset, string feed, string type, bool viaRegistry)
    {
        using var env = ProviderConnectionEnvironmentScope.Clear();
        var provider = Substitute.For<IAlpacaAssetStream>();
        provider.ProviderId.Returns(id);
        provider.ProviderDisplayName.Returns("Independent asset");
        provider.ProviderCapabilities.Returns(ProviderCapabilities.Streaming());
        provider.IsSubscriptionAvailable.Returns(true);
        provider.AssetClass.Returns(asset);
        var observed = new ProviderStreamDiagnostics(asset, feed, "Configured",
            ProviderConnectionLifecycleState.Connected, true, false, null)
        {
            RequestedSubscriptions = 1,
            AcknowledgedSubscriptions = 1
        };
        // A profile placeholder for another product has no authority over that product.
        var unrelated = observed with { AssetClass = MarketDataAssetClass.Equities, Feed = "iex" };
        var socket = new WebSocketConnectionDiagnostics(id, ProviderConnectionLifecycleState.Connected,
            WebSocketState.Open, true, false, 0, null, null, null, null, null, null, null, null, null,
            ActiveSubscriptions: 1, Streams: [observed, unrelated]);
        provider.GetConnectionDiagnosticsSnapshot().Returns(socket);
        var equities = Substitute.For<IProviderMetadata, IProviderConnectionDiagnosticsSource>();
        equities.ProviderId.Returns("alpaca");
        equities.ProviderDisplayName.Returns("Alpaca");
        equities.ProviderCapabilities.Returns(ProviderCapabilities.Streaming());
        ((IProviderConnectionDiagnosticsSource)equities).GetConnectionDiagnosticsSnapshot().Returns(
            socket with { IsConnected = false, Streams = [unrelated], LifecycleState = ProviderConnectionLifecycleState.Disconnected });
        await using var app = await CreateAppAsync(services =>
        {
            if (!viaRegistry)
                services.AddSingleton<IAlpacaAssetStream>(provider);
            services.AddSingleton(_ =>
            {
                var registry = new ProviderRegistry();
                registry.Register(equities);
                if (viaRegistry)
                    registry.Register(provider);
                return registry;
            });
        });
        var configuration = app.Services.GetRequiredService<ConfigStore>();
        await configuration.SaveAsync(configuration.Load() with { Alpaca = new AlpacaOptions(Feed: "iex", OptionsFeed: "opra") });
        await app.Services.GetRequiredService<IProviderCredentialStore>().SaveAsync(new ProviderCredentialSaveRequest(
            "alpaca", new Dictionary<string, string?> { ["KeyId"] = "test-key", ["SecretKey"] = "test-secret" },
            Environment: "paper", Actor: "test"));
        using var client = app.GetTestClient();
        async Task<string> State(string target)
        {
            var report = await client.GetFromJsonAsync<InstrumentCapabilityAvailabilityReportDto>(
                UiApiRoutes.ProviderInstrumentAvailability, JsonOptions);
            return report!.InstrumentTypes.Single(item => item.InstrumentType == target)
                .Workflows.Single(workflow => workflow.Workflow == InstrumentWorkflowNames.Streaming)
                .Providers.Single(row => row.ProviderId == "alpaca").State;
        }

        (await State(type)).Should().Be(InstrumentWorkflowProviderStates.Ready);
        (await State("Equity")).Should().Be(InstrumentWorkflowProviderStates.NotConnected);
        (await State(type == "Crypto" ? "EquityOption" : "Crypto")).Should().Be(InstrumentWorkflowProviderStates.NotConnected);
        provider.GetConnectionDiagnosticsSnapshot().Returns(socket with { IsConnected = false });
        (await State(type)).Should().Be(InstrumentWorkflowProviderStates.NotConnected);
        await provider.DidNotReceive().ConnectAsync(Arg.Any<CancellationToken>());
    }

    [Theory]
    [InlineData(0, null, InstrumentWorkflowProviderStates.NotConnected)]
    [InlineData(1, "NotAuthorized", InstrumentWorkflowProviderStates.Degraded)]
    [InlineData(1, null, InstrumentWorkflowProviderStates.Ready)]
    public async Task InstrumentAvailability_BindsThePolygonGrantToTheConnectedRoute(
        int acknowledged, string? rejection, string expected)
    {
        using var env = ProviderConnectionEnvironmentScope.Clear();
        var provider = Substitute.For<IProviderMetadata, IProviderConnectionDiagnosticsSource>();
        provider.ProviderId.Returns("polygon");
        provider.ProviderDisplayName.Returns("Polygon");
        provider.ProviderCapabilities.Returns(ProviderCapabilities.Streaming());
        var stream = new ProviderStreamDiagnostics(MarketDataAssetClass.Equities, "stocks:live", "Unconfirmed",
            ProviderConnectionLifecycleState.Connected, true, false, null)
        {
            RequestedSubscriptions = 1,
            AcknowledgedSubscriptions = acknowledged,
            LastControlRejection = rejection
        };
        ((IProviderConnectionDiagnosticsSource)provider).GetConnectionDiagnosticsSnapshot().Returns(
            new WebSocketConnectionDiagnostics("Polygon", ProviderConnectionLifecycleState.Connected,
                WebSocketState.Open, true, false, 0, null, null, null, null, null, null, null, null, null,
                ActiveSubscriptions: acknowledged, Streams: [stream]));
        await using var app = await CreateAppAsync(services => services.AddSingleton(_ =>
        {
            var registry = new ProviderRegistry();
            registry.Register(provider);
            return registry;
        }));
        var configuration = app.Services.GetRequiredService<ConfigStore>();
        await configuration.SaveAsync(configuration.Load() with { Polygon = new PolygonOptions(Feed: "stocks") });
        await app.Services.GetRequiredService<IProviderCredentialStore>().SaveAsync(new ProviderCredentialSaveRequest(
            "polygon", new Dictionary<string, string?> { ["ApiKey"] = "synthetic-test-key" }, Actor: "test"));
        using var client = app.GetTestClient();
        var report = await client.GetFromJsonAsync<InstrumentCapabilityAvailabilityReportDto>(UiApiRoutes.ProviderInstrumentAvailability, JsonOptions);
        string State(string type) => report!.InstrumentTypes.Single(item => item.InstrumentType == type)
            .Workflows.Single(w => w.Workflow == InstrumentWorkflowNames.Streaming)
            .Providers.Single(p => p.ProviderId == "polygon").State;
        State("Equity").Should().Be(expected);
        State("Forex").Should().Be(InstrumentWorkflowProviderStates.NotConnected);
        State("Crypto").Should().Be(InstrumentWorkflowProviderStates.NotConnected);
        State("EquityOption").Should().Be(InstrumentWorkflowProviderStates.NotConnected);
    }

    [Theory]
    [InlineData(false, false, InstrumentWorkflowProviderStates.Disabled)]
    [InlineData(false, true, InstrumentWorkflowProviderStates.NotConnected)]
    [InlineData(true, true, InstrumentWorkflowProviderStates.Disabled)]
    public async Task GetInstrumentAvailability_CollectionSourceOnlyControlsStreaming(
        bool disableModule, bool enableSecondSource, string expectedStreaming)
    {
        using var env = ProviderConnectionEnvironmentScope.Clear();
        await using var app = await CreateAppAsync();
        var configuration = app.Services.GetRequiredService<ConfigStore>();
        await configuration.SaveAsync(configuration.Load() with
        {
            DataSources = new DataSourcesConfig(Sources:
            [
                new DataSourceConfig("alpaca-disabled", "Disabled collection", DataSourceKind.Alpaca, Enabled: false),
                new DataSourceConfig("alpaca-secondary", "Secondary collection", DataSourceKind.Alpaca, Enabled: enableSecondSource)
            ]),
            Backfill = new BackfillConfig(Providers: new BackfillProvidersConfig(Alpaca: new AlpacaBackfillConfig(Enabled: true))),
            ProviderModules = disableModule ? new ProviderModulesConfig(new() { ["alpaca"] = new(Enabled: false) }) : null
        });
        var credentials = app.Services.GetRequiredService<IProviderCredentialStore>();
        await credentials.SaveAsync(new ProviderCredentialSaveRequest("alpaca",
            new Dictionary<string, string?> { ["KeyId"] = "test-key", ["SecretKey"] = "test-secret" },
            Environment: "paper", Actor: "test"));

        using var client = app.GetTestClient();
        var report = await client.GetFromJsonAsync<InstrumentCapabilityAvailabilityReportDto>(UiApiRoutes.ProviderInstrumentAvailability, JsonOptions);
        var workflows = report!.InstrumentTypes.Single(type => type.InstrumentType == "Equity").Workflows;
        workflows.Single(w => w.Workflow == InstrumentWorkflowNames.Streaming).Providers
            .Should().ContainSingle(p => p.ProviderId == "alpaca").Which.State.Should().Be(expectedStreaming);
        var expectedRequestResponse = disableModule ? InstrumentWorkflowProviderStates.Disabled : InstrumentWorkflowProviderStates.Ready;
        foreach (var workflow in new[] { InstrumentWorkflowNames.Backfill, InstrumentWorkflowNames.SymbolSearch })
        {
            workflows.Single(w => w.Workflow == workflow).Providers.Should().ContainSingle(p => p.ProviderId == "alpaca")
                .Which.State.Should().Be(expectedRequestResponse);
        }
        report.InstrumentTypes.Single(type => type.InstrumentType == "EquityOption").Workflows
            .Single(w => w.Workflow == InstrumentWorkflowNames.OptionsChain).Providers.Should()
            .ContainSingle(p => p.ProviderId == "alpaca").Which.State.Should().Be(expectedRequestResponse);
    }

    [Theory]
    [InlineData(true, null, InstrumentWorkflowProviderStates.Ready)]
    [InlineData(true, false, InstrumentWorkflowProviderStates.Ready)]
    [InlineData(false, true, InstrumentWorkflowProviderStates.NotConnected)]
    public async Task GetInstrumentAvailability_PrefersLiveDiagnosticsForTheRegisteredProvider(
        bool connected, bool? retainedConnected, string expected)
    {
        using var env = ProviderConnectionEnvironmentScope.Clear();
        var live = Substitute.For<IProviderMetadata, IProviderConnectionDiagnosticsSource>();
        live.ProviderId.Returns("synthetic");
        live.ProviderDisplayName.Returns("ibkr");
        live.ProviderCapabilities.Returns(ProviderCapabilities.Streaming());
        ((IProviderConnectionDiagnosticsSource)live).GetConnectionDiagnosticsSnapshot().Returns(
            new WebSocketConnectionDiagnostics("ibkr",
                connected ? ProviderConnectionLifecycleState.Connected : ProviderConnectionLifecycleState.Disconnected,
                WebSocketState.None, connected, false, 0, null, null, null, null, null, null, null, null, null));
        await using var app = await CreateAppAsync(services =>
        {
            services.AddSingleton(_ =>
            {
                var registry = new ProviderRegistry();
                registry.Register(live);
                return registry;
            });
        });
        var statusDirectory = Path.Combine(app.Services.GetRequiredService<ConfigStore>().GetDataRoot(), "_status");
        if (retainedConnected is { } retained)
        {
            var observedAt = DateTimeOffset.UtcNow.AddMinutes(-1);
            var metrics = new ProviderMetricsStatus(observedAt,
            [
                new ProviderMetrics("synthetic", "Streaming", retained,
                    TradesReceived: 0, DepthUpdatesReceived: 0, QuotesReceived: 0,
                    ConnectionAttempts: 1, ConnectionFailures: retained ? 0 : 1, MessagesDropped: 0,
                    ActiveSubscriptions: 0, AverageLatencyMs: 0, MinLatencyMs: 0, MaxLatencyMs: 0,
                    DataQualityScore: 0, ConnectionSuccessRate: 0, Timestamp: observedAt)
            ], TotalProviders: 1, HealthyProviders: retained ? 1 : 0);
            Directory.CreateDirectory(statusDirectory);
            await File.WriteAllTextAsync(Path.Combine(statusDirectory, "providers.json"),
                System.Text.Json.JsonSerializer.Serialize(metrics, JsonOptions));
        }

        using var client = app.GetTestClient();
        var report = await client.GetFromJsonAsync<InstrumentCapabilityAvailabilityReportDto>(
            UiApiRoutes.ProviderInstrumentAvailability + "?instrumentType=Equity", JsonOptions);

        var streaming = report!.InstrumentTypes.Single().Workflows.Single(w => w.Workflow == InstrumentWorkflowNames.Streaming);
        streaming.Providers.Should().ContainSingle(p => p.ProviderId == "synthetic").Which.State.Should().Be(expected);
        streaming.Providers.Should().ContainSingle(p => p.ProviderId == "ibkr").Which.State
            .Should().Be(InstrumentWorkflowProviderStates.NotConnected);
    }

    [Fact]
    public async Task GetProviderCatalog_UsesRegisteredInventoryEvenWhenFamilyCatalogContainsMoreProviders()
    {
        await using var app = await CreateAppAsync(services =>
        {
            services.AddSingleton<ProviderRegistry>();
            services.AddSingleton<IProviderCatalog>(new RuntimeProviderCatalog());
        });
        app.Services.GetRequiredService<IProviderCatalog>().Get("yahoo").Should().NotBeNull();

        using var client = app.GetTestClient();
        using var response = await client.GetAsync(UiApiRoutes.ProviderCatalog);
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var catalog = await response.Content.ReadFromJsonAsync<ProviderCatalogResponse>(JsonOptions);
        catalog.Should().NotBeNull();
        catalog!.Providers.Should().BeEmpty("the family metadata must not add unregistered adapters to this endpoint");
        catalog.TotalCount.Should().Be(0);

        using var detail = await client.GetAsync(UiApiRoutes.ProviderCatalog + "/yahoo");
        detail.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Theory]
    [InlineData(null, InstrumentWorkflowProviderStates.NotConnected)]
    [InlineData(false, InstrumentWorkflowProviderStates.NotConnected)]
    [InlineData(true, InstrumentWorkflowProviderStates.Ready)]
    public async Task GetInstrumentAvailability_StreamingRequiresRuntimeConnectionEvidence(bool? connected, string expected)
    {
        using var env = ProviderConnectionEnvironmentScope.Clear();
        await using var app = await CreateAppAsync();
        if (connected is { } isConnected)
        {
            var observedAt = DateTimeOffset.UtcNow;
            var metrics = new ProviderMetricsStatus(observedAt,
            [
                new ProviderMetrics("synthetic", "Streaming", isConnected,
                    TradesReceived: 0, DepthUpdatesReceived: 0, QuotesReceived: 0,
                    ConnectionAttempts: 1, ConnectionFailures: 0, MessagesDropped: 0,
                    ActiveSubscriptions: 0, AverageLatencyMs: 0, MinLatencyMs: 0, MaxLatencyMs: 0,
                    DataQualityScore: 0, ConnectionSuccessRate: 0, Timestamp: observedAt)
            ], TotalProviders: 1, HealthyProviders: isConnected ? 1 : 0);
            var statusDirectory = Path.Combine(app.Services.GetRequiredService<ConfigStore>().GetDataRoot(), "_status");
            Directory.CreateDirectory(statusDirectory);
            await File.WriteAllTextAsync(Path.Combine(statusDirectory, "providers.json"),
                System.Text.Json.JsonSerializer.Serialize(metrics, JsonOptions));
        }

        using var client = app.GetTestClient();
        var report = await client.GetFromJsonAsync<InstrumentCapabilityAvailabilityReportDto>(
            UiApiRoutes.ProviderInstrumentAvailability + "?instrumentType=Equity", JsonOptions);

        var streaming = report!.InstrumentTypes.Single().Workflows.Single(w => w.Workflow == InstrumentWorkflowNames.Streaming);
        streaming.Providers.Should().ContainSingle(p => p.ProviderId == "synthetic").Which.State.Should().Be(expected);
        streaming.Providers.Should().ContainSingle(p => p.ProviderId == "ibkr").Which.State
            .Should().Be(InstrumentWorkflowProviderStates.NotConnected);
    }

    [Fact]
    public async Task GetInstrumentAvailability_JoinsTheMatrixWithReadiness_AndRejectsAnUnknownTypeWithTheKnownList()
    {
        using var env = ProviderConnectionEnvironmentScope.Clear();
        await using var app = await CreateAppAsync();
        using var client = app.GetTestClient();

        var report = await client.GetFromJsonAsync<InstrumentCapabilityAvailabilityReportDto>(
            UiApiRoutes.ProviderInstrumentAvailability + "?instrumentType=equity", JsonOptions);

        var equity = report!.InstrumentTypes.Should().ContainSingle().Subject;
        equity.InstrumentType.Should().Be("Equity");
        equity.Workflows.Select(w => w.Workflow).Should().Equal(InstrumentWorkflowNames.All);
        report.ReadinessAsOf.Should().NotBeNull();
        var backfill = equity.Workflows.Single(w => w.Workflow == InstrumentWorkflowNames.Backfill);
        backfill.Providers.Should().Contain(p => p.ProviderId == "synthetic" && p.State == InstrumentWorkflowProviderStates.Disabled,
            "the default configuration does not opt into synthetic backfill");
        backfill.Providers.Should().Contain(p => p.ProviderId == "alpaca" && p.State == InstrumentWorkflowProviderStates.CredentialsMissing,
            "a cleared environment leaves Alpaca without keys");
        backfill.Providers.Where(p => p.State == InstrumentWorkflowProviderStates.Ready).Should().NotContain(p => p.ProviderId == "alpaca");

        using var unknown = await client.GetAsync(UiApiRoutes.ProviderInstrumentAvailability + "?instrumentType=Spaceship");
        unknown.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await unknown.Content.ReadAsStringAsync()).Should().Contain("Known instrument types").And.Contain("Bond");
    }

    [Theory]
    [InlineData(false, InstrumentWorkflowAvailabilityStates.Available, InstrumentWorkflowProviderStates.Ready)]
    [InlineData(true, InstrumentWorkflowAvailabilityStates.NotConfigured, InstrumentWorkflowProviderStates.Disabled)]
    public async Task GetInstrumentAvailability_ReportsPublicEdgarSearchAndHonorsModuleDisable(
        bool disableModule, string expectedWorkflow, string expectedProvider)
    {
        using var env = ProviderConnectionEnvironmentScope.Clear();
        await using var app = await CreateAppAsync();
        if (disableModule)
        {
            var store = app.Services.GetRequiredService<ConfigStore>();
            await store.SaveAsync(store.Load() with
            {
                ProviderModules = new ProviderModulesConfig(new() { ["edgar"] = new(Enabled: false) })
            });
        }

        using var client = app.GetTestClient();
        var report = await client.GetFromJsonAsync<InstrumentCapabilityAvailabilityReportDto>(
            UiApiRoutes.ProviderInstrumentAvailability + "?instrumentType=Equity", JsonOptions);
        var equity = report!.InstrumentTypes.Single();
        var search = equity.Workflows.Single(w => w.Workflow == InstrumentWorkflowNames.SymbolSearch);
        search.State.Should().Be(expectedWorkflow);
        search.SyntheticOnly.Should().BeFalse();
        search.Providers.Should().ContainSingle(p => p.ProviderId == "edgar").Which.State.Should().Be(expectedProvider);

        var streaming = equity.Workflows.Single(w => w.Workflow == InstrumentWorkflowNames.Streaming);
        streaming.Providers.Should().ContainSingle(p => p.ProviderId == "nyse").Which.State
            .Should().Be(InstrumentWorkflowProviderStates.NotReported);
        var readiness = await client.GetFromJsonAsync<ProviderReadinessSummaryDto>(UiApiRoutes.ProviderReadiness, JsonOptions);
        readiness!.Providers.Should().NotContain(provider => provider.ProviderId == "edgar");
    }

    [Theory]
    [InlineData("interactive-brokers", "")]
    [InlineData("interactive-brokers", "Streaming")]
    [InlineData("named-gateway", " IB ")]
    public async Task GetProviderReadiness_AliasedMetricsRetainConnectionFailureEvidence(string providerId, string providerType)
    {
        using var env = ProviderConnectionEnvironmentScope.Clear();
        await using var app = await CreateAppAsync();
        var configStore = app.Services.GetRequiredService<ConfigStore>();
        var observedAt = new DateTimeOffset(2026, 10, 5, 12, 0, 0, TimeSpan.Zero);
        var metrics = new ProviderMetricsStatus(observedAt,
        [
            new ProviderMetrics(providerId, providerType, IsConnected: false,
                TradesReceived: 0, DepthUpdatesReceived: 0, QuotesReceived: 0,
                ConnectionAttempts: 1, ConnectionFailures: 1, MessagesDropped: 0,
                ActiveSubscriptions: 0, AverageLatencyMs: 0, MinLatencyMs: 0, MaxLatencyMs: 0,
                DataQualityScore: 0, ConnectionSuccessRate: 0, Timestamp: observedAt)
        ], TotalProviders: 1, HealthyProviders: 0);
        var statusDirectory = Path.Combine(configStore.GetDataRoot(), "_status");
        Directory.CreateDirectory(statusDirectory);
        await File.WriteAllTextAsync(Path.Combine(statusDirectory, "providers.json"),
            System.Text.Json.JsonSerializer.Serialize(metrics, JsonOptions));

        var connections = await app.Services.GetRequiredService<ProviderConnectionLifecycleService>().GetConnectionsAsync();
        connections.Should().ContainSingle(row => row.ProviderId == "ibkr").Subject.Health
            .Should().Be(ProviderContinuityHealthDto.Degraded);
        connections.Should().ContainSingle(row => row.ProviderId == "alpaca").Subject.Health
            .Should().NotBe(ProviderContinuityHealthDto.Degraded);

        var readiness = await app.GetTestClient().GetFromJsonAsync<ProviderReadinessSummaryDto>(UiApiRoutes.ProviderReadiness, JsonOptions);

        var row = readiness!.Providers.Should().ContainSingle(provider => provider.ProviderId == "ibkr").Subject;
        row.Status.Should().Be(ProviderReadinessStatusDto.Degraded);
        row.ConnectionHealth.Should().Be(ProviderContinuityHealthDto.Degraded);
        row.FallbackActive.Should().BeTrue();
        row.LastFailureAt.Should().Be(observedAt);
    }

    [Theory]
    [InlineData("IB", true)]
    [InlineData("IB", false)]
    [InlineData("Streaming", true)]
    public async Task GetProviderReadiness_ConnectionMetricsDoNotCrossProviderFamilies(string providerType, bool configureSource)
    {
        using var env = ProviderConnectionEnvironmentScope.Clear();
        await using var app = await CreateAppAsync();
        var configStore = app.Services.GetRequiredService<ConfigStore>();
        if (configureSource)
        {
            await configStore.SaveAsync(configStore.Load() with
            {
                DataSources = new DataSourcesConfig(Sources:
                [
                    new DataSourceConfig("alpaca", "Named IB connection", DataSourceKind.IB, Enabled: true)
                ])
            });
        }

        var observedAt = new DateTimeOffset(2026, 10, 5, 12, 0, 0, TimeSpan.Zero);
        var metrics = new ProviderMetricsStatus(observedAt,
        [
            new ProviderMetrics("alpaca", providerType, IsConnected: false,
                TradesReceived: 0, DepthUpdatesReceived: 0, QuotesReceived: 0,
                ConnectionAttempts: 1, ConnectionFailures: 1, MessagesDropped: 0,
                ActiveSubscriptions: 0, AverageLatencyMs: 0, MinLatencyMs: 0, MaxLatencyMs: 0,
                DataQualityScore: 0, ConnectionSuccessRate: 0, Timestamp: observedAt)
        ], TotalProviders: 1, HealthyProviders: 0);
        var statusDirectory = Path.Combine(configStore.GetDataRoot(), "_status");
        Directory.CreateDirectory(statusDirectory);
        await File.WriteAllTextAsync(Path.Combine(statusDirectory, "providers.json"),
            System.Text.Json.JsonSerializer.Serialize(metrics, JsonOptions));

        var connections = await app.Services.GetRequiredService<ProviderConnectionLifecycleService>().GetConnectionsAsync();
        connections.Should().ContainSingle(row => row.ProviderId == "ibkr").Subject.Health
            .Should().Be(ProviderContinuityHealthDto.Degraded);
        connections.Should().ContainSingle(row => row.ProviderId == "alpaca").Subject.Health
            .Should().NotBe(ProviderContinuityHealthDto.Degraded);

        var readiness = await app.GetTestClient().GetFromJsonAsync<ProviderReadinessSummaryDto>(UiApiRoutes.ProviderReadiness, JsonOptions);

        var ibkr = readiness!.Providers.Should().ContainSingle(provider => provider.ProviderId == "ibkr").Subject;
        ibkr.Status.Should().Be(ProviderReadinessStatusDto.Degraded);
        ibkr.ConnectionHealth.Should().Be(ProviderContinuityHealthDto.Degraded);
        ibkr.FallbackActive.Should().BeTrue();
        ibkr.LastFailureAt.Should().Be(observedAt);
        var alpaca = readiness.Providers.Should().ContainSingle(provider => provider.ProviderId == "alpaca").Subject;
        alpaca.ConnectionHealth.Should().NotBe(ProviderContinuityHealthDto.Degraded);
        alpaca.FallbackActive.Should().BeFalse();
        alpaca.LastFailureAt.Should().BeNull();
        alpaca.Evidence.Should().NotContain(evidence =>
            evidence.Kind == ProviderReadinessEvidenceKindDto.Connection &&
            evidence.Detail.Contains("1 failure(s)", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("primary-account")]
    [InlineData("alpaca")]
    public async Task GetProviderReadiness_ConfiguredConnectionIdDoesNotCreateOrShadowProviderFamily(string connectionId)
    {
        using var env = ProviderConnectionEnvironmentScope.Clear();
        await using var app = await CreateAppAsync();
        var client = app.GetTestClient();
        var baseline = await client.GetFromJsonAsync<ProviderReadinessSummaryDto>(UiApiRoutes.ProviderReadiness, JsonOptions);
        var configStore = app.Services.GetRequiredService<ConfigStore>();
        await configStore.SaveAsync(configStore.Load() with
        {
            DataSources = new DataSourcesConfig(Sources:
            [
                new DataSourceConfig(connectionId, "Named IB connection", DataSourceKind.IB, Enabled: false)
            ])
        });

        var readiness = await client.GetFromJsonAsync<ProviderReadinessSummaryDto>(UiApiRoutes.ProviderReadiness, JsonOptions);

        readiness.Should().NotBeNull();
        readiness!.Providers.Select(row => row.ProviderId).Should()
            .BeEquivalentTo(baseline!.Providers.Select(row => row.ProviderId));
        readiness.Providers.Should().ContainSingle(row => row.ProviderId == "ibkr")
            .Subject.IsEnabled.Should().BeFalse();
        readiness.Providers.Should().ContainSingle(row => row.ProviderId == "alpaca")
            .Subject.IsEnabled.Should().BeTrue("an IB connection ID cannot disable the Alpaca family");
    }

    [Theory]
    [InlineData("interactive-brokers")]
    [InlineData(" IB ")]
    public async Task GetProviderReadiness_DisabledModuleAliasOverridesHealthyConnectionAndEnabledSource(string moduleAlias)
    {
        using var env = ProviderConnectionEnvironmentScope.Clear();
        await using var app = await CreateAppAsync();
        var configStore = app.Services.GetRequiredService<ConfigStore>();
        await configStore.SaveAsync(configStore.Load() with
        {
            DataSources = new DataSourcesConfig(Sources:
            [
                new DataSourceConfig("ibkr", "Configured IB connection", DataSourceKind.IB, Enabled: true)
            ]),
            ProviderModules = new ProviderModulesConfig(new()
            {
                [moduleAlias] = new(Enabled: false)
            })
        });
        var connections = await app.Services.GetRequiredService<ProviderConnectionLifecycleService>().GetConnectionsAsync();
        connections.Should().ContainSingle(row => row.ProviderId == "ibkr").Subject.Health
            .Should().Be(ProviderContinuityHealthDto.Healthy);

        var readiness = await app.GetTestClient().GetFromJsonAsync<ProviderReadinessSummaryDto>(UiApiRoutes.ProviderReadiness, JsonOptions);

        readiness.Should().NotBeNull();
        var row = readiness!.Providers.Should().ContainSingle(provider => provider.ProviderId == "ibkr").Subject;
        row.IsEnabled.Should().BeFalse();
        row.Status.Should().Be(ProviderReadinessStatusDto.Review,
            "retained healthy connection evidence cannot override an explicitly disabled provider family");
    }

    [Theory]
    [InlineData("ib")]
    [InlineData("interactive-brokers")]
    [InlineData(" INTERACTIVEBROKERS ")]
    public async Task GetProviderReadiness_ConfiguredAliasProjectsOneCanonicalFamily(string configuredAlias)
    {
        using var env = ProviderConnectionEnvironmentScope.Clear();
        await using var app = await CreateAppAsync();
        var configStore = app.Services.GetRequiredService<ConfigStore>();
        await configStore.SaveAsync(configStore.Load() with
        {
            DataSources = new DataSourcesConfig(Sources:
            [
                new DataSourceConfig(configuredAlias, "Configured IB connection", DataSourceKind.IB, Enabled: false)
            ])
        });

        var readiness = await app.GetTestClient().GetFromJsonAsync<ProviderReadinessSummaryDto>(UiApiRoutes.ProviderReadiness, JsonOptions);

        readiness.Should().NotBeNull();
        var row = readiness!.Providers.Should().ContainSingle(provider => provider.ProviderId == "ibkr").Subject;
        row.IsEnabled.Should().BeFalse();
        readiness.Providers.Should().NotContain(provider =>
            provider.ProviderId == "ib" || provider.ProviderId == "interactive-brokers" || provider.ProviderId == "interactivebrokers");
    }

    [Fact]
    public async Task GetProviderReadiness_NamedConnectionJoinsMetricsWithoutCreatingAnotherProviderFamily()
    {
        using var env = ProviderConnectionEnvironmentScope.Clear();
        await using var app = await CreateAppAsync();
        var configStore = app.Services.GetRequiredService<ConfigStore>();
        const string connectionId = "paper-trading-session-1";
        var timestamp = new DateTimeOffset(2026, 10, 1, 12, 0, 0, TimeSpan.Zero);
        await configStore.SaveAsync(configStore.Load() with
        {
            DataSources = new DataSourcesConfig(Sources:
            [
                new DataSourceConfig(connectionId, "Configured IB connection", DataSourceKind.IB, Enabled: true)
            ])
        });
        var metricsPath = new Meridian.Application.UI.ConfigStore(configStore.ConfigPath).GetProviderMetricsPath();
        Directory.CreateDirectory(Path.GetDirectoryName(metricsPath)!);
        var metrics = new ProviderMetricsStatus(timestamp,
        [
            new ProviderMetrics(connectionId, "Streaming", true, 0, 0, 0, 1, 0, 0, 1, 5, 5, 5, 1, 1, timestamp)
        ], 1, 1);
        await File.WriteAllTextAsync(metricsPath, System.Text.Json.JsonSerializer.Serialize(metrics, JsonOptions));

        var readiness = await app.GetTestClient().GetFromJsonAsync<ProviderReadinessSummaryDto>(UiApiRoutes.ProviderReadiness, JsonOptions);

        var row = readiness!.Providers.Should().ContainSingle(provider => provider.ProviderId == "ibkr").Subject;
        row.IsConnected.Should().BeTrue();
        row.LastSuccessfulAt.Should().Be(timestamp);
        readiness.Providers.Should().NotContain(provider => provider.ProviderId == connectionId);
        configStore.Load().DataSources!.Sources!.Should().ContainSingle().Subject.Id.Should().Be(connectionId);
    }

    private static async Task VerifyPlaidCredentialsAsync(WebApplication app)
    {
        var store = app.Services.GetRequiredService<IProviderCredentialStore>();
        await store.SaveAsync(new ProviderCredentialSaveRequest(
            "plaid",
            new Dictionary<string, string?>
            {
                ["ClientId"] = "plaid-client-id",
                ["Secret"] = "plaid-secret"
            },
            Environment: "sandbox",
            Actor: "test"));
        await store.RecordVerificationAsync(new ProviderCredentialVerificationUpdate(
            "plaid",
            Success: true,
            ExternalAccountId: "item-1",
            Actor: "test"));
    }

    [Theory]
    [InlineData(PlaidItemStatusDto.PendingMapping, "Plaid mapping required", "mapping")]
    [InlineData(PlaidItemStatusDto.ExchangeIncomplete, "Plaid exchange incomplete", "exchange")]
    public async Task GetProviderReadiness_VerifiedCredentialsAloneCannotMakeTheFirstItemReady(
        PlaidItemStatusDto status, string label, string action)
    {
        using var env = ProviderConnectionEnvironmentScope.Clear();
        var ingestion = Substitute.For<IPlaidIngestionService>();
        ingestion.ListItemsAsync(Arg.Any<CancellationToken>()).Returns(new PlaidItemDto[]
        {
            new("new-item", "ins_1", "Bank", PlaidEnvironmentDto.Sandbox, status,
                "AccessToken:new-item", null, DateTimeOffset.UtcNow, null, null, null, null, null)
        });
        ingestion.ListAccountsAsync(null, Arg.Any<CancellationToken>()).Returns(Array.Empty<PlaidAccountDto>());
        await using var app = await CreateAppAsync(services => services.AddSingleton(ingestion));
        await VerifyPlaidCredentialsAsync(app);

        var readiness = await app.GetTestClient().GetFromJsonAsync<ProviderReadinessSummaryDto>(UiApiRoutes.ProviderReadiness, JsonOptions);
        var plaid = readiness!.Providers.Single(row => row.ProviderId == "plaid");
        plaid.Status.Should().Be(ProviderReadinessStatusDto.Review);
        plaid.RecommendedAction.Should().Contain(action);
        plaid.Evidence.Should().Contain(evidence => evidence.Label == label && evidence.Status == ProviderReadinessStatusDto.Review);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task GetProviderReadiness_ComposesCredentialAndPlaidEvidenceWithoutSecrets(bool incomplete)
    {
        using var env = ProviderConnectionEnvironmentScope.Clear();
        await using var app = await CreateAppAsync();
        ((FakePlaidConnectionRepository)app.Services.GetRequiredService<IPlaidConnectionRepository>()).Incomplete = incomplete;
        await VerifyPlaidCredentialsAsync(app);

        var response = await app.GetTestClient().GetAsync(UiApiRoutes.ProviderReadiness);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var readiness = await response.Content.ReadFromJsonAsync<ProviderReadinessSummaryDto>(JsonOptions);
        readiness.Should().NotBeNull();
        var plaid = readiness!.Providers.Should().ContainSingle(row => row.ProviderId == "plaid").Subject;
        plaid.Status.Should().Be(incomplete ? ProviderReadinessStatusDto.Review : ProviderReadinessStatusDto.Ready);
        plaid.Evidence.Any(evidence => evidence.Label == "Transaction sync" &&
            evidence.Status == ProviderReadinessStatusDto.Review).Should().Be(incomplete);
        plaid.CredentialState.Should().Be(ProviderCredentialStateDto.Verified);
        plaid.CredentialFields.Should().Contain(field =>
            field.Name == "ClientId" &&
            field.Label == "Client ID" &&
            field.Required &&
            field.InputKind == ProviderCredentialInputKindDto.Password);
        plaid.CredentialFields.Should().Contain(field =>
            field.Name == "Secret" &&
            field.Required &&
            field.InputKind == ProviderCredentialInputKindDto.Password);
        plaid.EnvironmentOptions.Should().Contain(option =>
            option.Value == "sandbox" &&
            option.Label == "Sandbox" &&
            option.IsDefault);
        plaid.EnvironmentOptions.Should().Contain(option => option.Value == "development");
        plaid.EnvironmentOptions.Should().Contain(option => option.Value == "production");
        plaid.Evidence.Should().Contain(evidence =>
            evidence.Kind == ProviderReadinessEvidenceKindDto.Plaid &&
            evidence.Detail.Contains("1 linked item(s), 1 account(s)", StringComparison.OrdinalIgnoreCase));
        plaid.Evidence.Should().Contain(evidence =>
            evidence.Label == "Plaid mapping required" && evidence.Status == ProviderReadinessStatusDto.Review);

        var alpaca = readiness.Providers.Should().ContainSingle(row => row.ProviderId == "alpaca").Subject;
        alpaca.CredentialFields.Should().Contain(field =>
            field.Name == "KeyId" &&
            field.Label == "Key ID" &&
            field.Required &&
            field.InputKind == ProviderCredentialInputKindDto.Password);
        alpaca.CredentialFields.Should().Contain(field =>
            field.Name == "SecretKey" &&
            field.Required &&
            field.InputKind == ProviderCredentialInputKindDto.Password);
        alpaca.EnvironmentOptions.Should().Contain(option => option.Value == "paper" && option.IsDefault);
        alpaca.EnvironmentOptions.Should().Contain(option => option.Value == "live");

        var quickBooks = readiness.Providers.Should().ContainSingle(row => row.ProviderId == "quickbooks").Subject;
        quickBooks.CredentialFields.Should().Contain(field =>
            field.Name == "ClientId" &&
            field.Label == "Client ID" &&
            field.Required &&
            field.InputKind == ProviderCredentialInputKindDto.Password);
        quickBooks.CredentialFields.Should().Contain(field =>
            field.Name == "ClientSecret" &&
            field.Required &&
            field.InputKind == ProviderCredentialInputKindDto.Password);
        quickBooks.CredentialFields.Should().Contain(field =>
            field.Name == "RefreshToken" &&
            field.Required &&
            field.InputKind == ProviderCredentialInputKindDto.Password);
        quickBooks.CredentialFields.Should().Contain(field =>
            field.Name == "RealmId" &&
            field.Required &&
            field.InputKind == ProviderCredentialInputKindDto.Text);
        quickBooks.CredentialFields.Should().Contain(field =>
            field.Name == "CompanyName" &&
            !field.Required &&
            field.InputKind == ProviderCredentialInputKindDto.Text);
        quickBooks.EnvironmentOptions.Should().Contain(option => option.Value == "sandbox" && option.IsDefault);
        quickBooks.EnvironmentOptions.Should().Contain(option => option.Value == "production");

        var quickBooksFixture = readiness.Providers.Should().ContainSingle(row => row.ProviderId == "quickbooks-fixture").Subject;
        quickBooksFixture.CredentialFields.Should().BeEmpty();
        quickBooksFixture.EnvironmentOptions.Should().BeEmpty();

        var raw = await response.Content.ReadAsStringAsync();
        raw.Should().NotContain("plaid-client-id");
        raw.Should().NotContain("plaid-secret");
    }

    private static async Task<WebApplication> CreateAppAsync(Action<IServiceCollection>? configureServices = null)
    {
        var root = Path.Combine(Path.GetTempPath(), "meridian-tests", "provider-readiness", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var configPath = Path.Combine(root, "appsettings.json");
        await File.WriteAllTextAsync(configPath, $$"""{"dataRoot":"{{Path.Combine(root, "data").Replace("\\", "\\\\")}}"}""");

        var builder = WebApplication.CreateBuilder(new WebApplicationOptions
        {
            EnvironmentName = Environments.Development
        });
        builder.WebHost.UseTestServer();
        builder.Services.AddLogging();
        builder.Services.AddSingleton<IProviderCredentialStore>(_ => new FileProviderCredentialStore(Path.Combine(root, "data")));
        builder.Services.AddSingleton(new ConfigStore(configPath));
        builder.Services.AddSingleton<IPlaidConnectionRepository>(new FakePlaidConnectionRepository());
        builder.Services.AddSingleton(NullLogger<ProviderConnectionLifecycleService>.Instance);
        builder.Services.AddSingleton<ProviderConnectionLifecycleService>();
        builder.Services.AddSingleton<ProviderReadinessService>();
        configureServices?.Invoke(builder.Services);
        builder.Services.AddRateLimiter(options =>
        {
            options.AddPolicy(UiEndpoints.MutationRateLimitPolicy, _ =>
                RateLimitPartition.GetNoLimiter<string>("test"));
        });

        var app = builder.Build();
        app.Use(async (context, next) =>
        {
            context.Items[LoginSessionMiddleware.CurrentUserPermissionsKey] = UserPermission.ManageCredentials | UserPermission.ViewConfig;
            context.Items[LoginSessionMiddleware.CurrentTenantIdKey] = "tenant-test";
            context.Items[LoginSessionMiddleware.CurrentUserCompanyIdKey] = "company-test";
            context.Items[LoginSessionMiddleware.CurrentUserKey] = "provider-readiness-test-operator";
            await next();
        });
        app.UseRateLimiter();
        app.MapProviderEndpoints(JsonOptions);

        await app.StartAsync();
        return app;
    }

    private static readonly System.Text.Json.JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = System.Text.Json.JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true
    };

    private sealed class FakePlaidConnectionRepository : IPlaidConnectionRepository
    {
        public bool Incomplete { get; set; }

        public Task<IReadOnlyList<PlaidItemDto>> ListItemsAsync(CancellationToken ct = default)
            => Task.FromResult<IReadOnlyList<PlaidItemDto>>(
            [
                new(
                    ItemId: "item-1",
                    InstitutionId: "ins_1",
                    InstitutionName: "Plaid Test Bank",
                    Environment: PlaidEnvironmentDto.Sandbox,
                    Status: PlaidItemStatusDto.Linked,
                    AccessTokenKey: "AccessToken:item-1",
                    TransactionsCursor: null,
                    LinkedAt: DateTimeOffset.UtcNow.AddDays(-1),
                    LastSyncedAt: DateTimeOffset.UtcNow,
                    ConsentExpiresAt: null,
                    LastWebhookType: null,
                    LastWebhookCode: null,
                    LastError: null,
                    TransactionsSyncIncomplete: Incomplete),
                new("pending", "ins_2", "Pending bank", PlaidEnvironmentDto.Sandbox, PlaidItemStatusDto.PendingMapping,
                    "AccessToken:pending", null, DateTimeOffset.UtcNow, null, null, null, null, null)
            ]);

        public Task<PlaidItemDto?> GetItemAsync(string itemId, CancellationToken ct = default)
            => Task.FromResult<PlaidItemDto?>(null);

        public Task<IReadOnlyList<PlaidAccountDto>> ListAccountsAsync(string? itemId = null, CancellationToken ct = default)
            => Task.FromResult<IReadOnlyList<PlaidAccountDto>>(
            [
                new(
                    PlaidAccountId: "account-1",
                    ItemId: "item-1",
                    Name: "Operating",
                    OfficialName: null,
                    Mask: "0000",
                    Type: "depository",
                    Subtype: "checking",
                    PersistentAccountId: null,
                    MeridianAccountId: null,
                    EntityId: null,
                    VerificationStatus: "verified"),
                new("pending-account", "pending", "Checking", null, null, "depository", null, null, null, null, null)
            ]);

        public Task<Guid> BeginLinkAttemptAsync(string tenantId, string companyId, string connectionId, CancellationToken ct)
            => throw new NotSupportedException();

        public Task RetainExchangedItemAsync(Guid attemptId, PlaidItemDto item, IReadOnlyList<PlaidAccountDto> accounts, CancellationToken ct)
            => throw new NotSupportedException();

        public Task UpsertItemAsync(PlaidItemDto item, IReadOnlyList<PlaidAccountDto> accounts, CancellationToken ct = default)
            => Task.CompletedTask;

        public Task UpdateConsentExpiryAsync(string itemId, DateTimeOffset expiresAt, CancellationToken ct = default)
            => Task.CompletedTask;

        public Task RestoreItemAccessAsync(string itemId, DateTimeOffset? consentExpiresAt, CancellationToken ct = default)
            => throw new NotSupportedException();

        public Task<PlaidTransferResult?> AppendTransferAsync(Guid pendingPaymentId, Func<IReadOnlyList<PlaidTransferResult>, PlaidTransferResult?> next, CancellationToken ct = default)
            => throw new NotSupportedException();

        public Task<bool> TryAppendTransferWebhookAsync(PlaidWebhookEventDto webhook, CancellationToken ct = default)
            => throw new NotSupportedException();

        public Task<DateTimeOffset?> GetLastTransferWebhookAtAsync(CancellationToken ct = default)
            => Task.FromResult<DateTimeOffset?>(null);

        public Task<IAsyncDisposable> AcquireItemSyncLeaseAsync(string itemId, CancellationToken ct = default)
            => throw new NotSupportedException();

        public Task<PlaidTransactionSyncWindow?> GetPendingTransactionsAsync(string itemId, CancellationToken ct = default)
            => throw new NotSupportedException();

        public Task StageTransactionsAsync(string itemId, string? expectedCursor, PlaidTransactionSyncWindow window, CancellationToken ct = default)
            => throw new NotSupportedException();

        public Task BeginTransactionSyncAsync(string itemId, string? expectedCursor, CancellationToken ct = default)
            => throw new NotSupportedException();

        public Task CommitTransactionSyncAsync(string itemId, string? expectedCursor, string? nextCursor, DateTimeOffset syncedAt, CancellationToken ct = default)
            => throw new NotSupportedException();

        public Task TouchLastSyncAsync(string itemId, DateTimeOffset syncedAt, CancellationToken ct = default)
            => throw new NotSupportedException();

        public Task UpdateAccountsAsync(string itemId, IReadOnlyList<PlaidAccountDto> accounts, CancellationToken ct = default)
            => throw new NotSupportedException();

        public Task UpdateTransactionsCursorAsync(string itemId, string? cursor, DateTimeOffset syncedAt, CancellationToken ct = default)
            => Task.CompletedTask;

        public Task UpdateItemStatusAsync(string itemId, PlaidItemStatusDto status, string? webhookType, string? webhookCode, string? error, CancellationToken ct = default)
            => Task.CompletedTask;

        public Task<bool> TryAppendWebhookAsync(PlaidWebhookEventDto webhook, CancellationToken ct = default)
            => Task.FromResult(true);

        public Task RecordTransferAsync(PlaidTransferResult result, CancellationToken ct = default)
            => Task.CompletedTask;

        public Task<IReadOnlyList<PlaidTransferResult>> GetTransfersForPaymentAsync(Guid pendingPaymentId, CancellationToken ct = default)
            => Task.FromResult<IReadOnlyList<PlaidTransferResult>>([]);

        public Task<bool> TryBeginTransferAsync(PlaidTransferResult authorized, CancellationToken ct = default)
            => Task.FromResult(false);
    }

    private sealed class ProviderConnectionEnvironmentScope : IDisposable
    {
        private static readonly string[] Names =
        [
            AlpacaCredentialEnvironment.KeyIdName,
            AlpacaCredentialEnvironment.SecretKeyName,
            "PLAID_CLIENT_ID",
            "PLAID_SECRET",
            "PLAID_SANDBOX_SECRET",
            "PLAID_DEVELOPMENT_SECRET"
        ];

        private readonly Dictionary<string, string?> _original = new(StringComparer.Ordinal);

        private ProviderConnectionEnvironmentScope()
        {
            foreach (var name in Names)
            {
                _original[name] = Environment.GetEnvironmentVariable(name);
                Environment.SetEnvironmentVariable(name, null);
            }
        }

        public static ProviderConnectionEnvironmentScope Clear() => new();

        public void Dispose()
        {
            foreach (var (name, value) in _original)
            {
                Environment.SetEnvironmentVariable(name, value);
            }
        }
    }
}
