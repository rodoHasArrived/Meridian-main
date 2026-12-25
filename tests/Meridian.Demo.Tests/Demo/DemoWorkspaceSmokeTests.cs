using System;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading.Tasks;
using FluentAssertions;
using Meridian.Application.Composition;
using Meridian.Contracts.Api;
using Meridian.Contracts.Configuration;
using Meridian.Contracts.Tenancy;
using Meridian.Execution.Models;
using Meridian.Execution.Services;
using Meridian.Identity.Auth;
using Meridian.Storage;
using Meridian.Storage.AssetOperations;
using Meridian.Storage.Banking;
using Meridian.Storage.DirectLending;
using Meridian.Storage.FundAccounts;
using Meridian.Storage.FundStructure;
using Meridian.Storage.Ledger;
using Meridian.Storage.MoneyMarket;
using Meridian.Storage.SecurityMaster;
using Meridian.TestSupport;
using Meridian.Tests.TestHelpers;
using Meridian.Tests.TestSupport;
using Meridian.Ui.Shared.Endpoints;
using Meridian.Ui.Shared.Services;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Xunit;
using ConfigStore = Meridian.Ui.Shared.Services.ConfigStore;

namespace Meridian.Tests.Demo;

/// <summary>
/// Demo-smoke: seeds the isolated demo workspace, boots the workstation host against the seeded demo
/// root, and asserts the key screens render populated — not empty and not HTTP 501. A broken first-run
/// fails this check instead of a first evaluation.
/// </summary>
[Trait("Category", "Integration")]
[Collection("Sequential")]
public sealed class DemoWorkspaceSmokeTests : IAsyncLifetime
{
    private static readonly JsonSerializerOptions ServerJsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Converters = { new JsonStringEnumConverter() },
    };

    private readonly EnvironmentSnapshot _env = new();
    private WebApplication? _app;
    private bool _appStopped;
    private HttpClient? _client;
    private string? _tempRoot;
    private ProviderCatalogTestLease? _providerCatalogLease;
    private readonly List<PostgresTestSchemaEnvironmentScope> _databaseSchemaScopes = [];

    public async Task InitializeAsync()
    {
        try
        {
            await InitializeCoreAsync();
        }
        catch (Exception initializationError)
        {
            try
            {
                await DisposeAsync();
            }
            catch (Exception cleanupError)
            {
                throw new AggregateException(
                    "Demo smoke initialization and cleanup failed.",
                    initializationError,
                    cleanupError);
            }

            throw;
        }
    }

    private async Task InitializeCoreAsync()
    {
        _env.Capture(
            "MDC_AUTH_MODE",
            "MDC_API_KEY",
            "MDC_ANONYMOUS_ROLE",
            "MDC_ANONYMOUS_TENANT",
            "MDC_USERNAME",
            "MDC_PASSWORD_HASH",
            "MDC_USERS",
            "MDC_DISABLE_RATE_LIMIT",
            TenantScopeEnforcementOptions.EnvironmentVariable,
            "MERIDIAN_USE_INMEMORY_GOVERNANCE",
            DemoWorkspaceLayout.DemoModeEnvironmentVariable,
            "DOTNET_ENVIRONMENT",
            "ASPNETCORE_ENVIRONMENT",
            "LEAN_PATH",
            "LEAN_DATA_PATH",
            "LEAN_EXPORT_INTERVAL_SECONDS");
        _env.Capture(MeridianDatabaseEnvironment.PropagatedConnectionStringVariables.ToArray());
        _env.Capture(
            "MERIDIAN_DIRECT_LENDING_CONNECTION_STRING",
            "MERIDIAN_REPORTING_CONNECTION_STRING");
        MeridianDatabaseEnvironment.ApplyUnifiedDatabaseUrl();

        Environment.SetEnvironmentVariable("MDC_AUTH_MODE", "optional");
        Environment.SetEnvironmentVariable("MDC_API_KEY", null);
        Environment.SetEnvironmentVariable("MDC_ANONYMOUS_ROLE", nameof(UserRole.Admin));
        Environment.SetEnvironmentVariable("MDC_ANONYMOUS_TENANT", null);
        Environment.SetEnvironmentVariable("MDC_USERNAME", null);
        Environment.SetEnvironmentVariable("MDC_PASSWORD_HASH", null);
        Environment.SetEnvironmentVariable("MDC_USERS", null);
        Environment.SetEnvironmentVariable("MDC_DISABLE_RATE_LIMIT", "true");
        Environment.SetEnvironmentVariable(TenantScopeEnforcementOptions.EnvironmentVariable, "fail-closed");
        Environment.SetEnvironmentVariable("MERIDIAN_USE_INMEMORY_GOVERNANCE", "true");
        Environment.SetEnvironmentVariable(DemoWorkspaceLayout.DemoModeEnvironmentVariable, "true");
        Environment.SetEnvironmentVariable("DOTNET_ENVIRONMENT", "Test");
        Environment.SetEnvironmentVariable("ASPNETCORE_ENVIRONMENT", "Test");
        Environment.SetEnvironmentVariable("LEAN_PATH", null);
        Environment.SetEnvironmentVariable("LEAN_DATA_PATH", null);
        Environment.SetEnvironmentVariable("LEAN_EXPORT_INTERVAL_SECONDS", null);

        await ConfigureIsolatedDatabaseSchemasAsync();

        _tempRoot = Path.Combine(Path.GetTempPath(), "meridian-demo-smoke", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempRoot);
        var baseDataRoot = Path.Combine(_tempRoot, "data");

        // Seed the isolated demo workspace directly. This is NOT what `--seed-demo --seed-only`
        // does end to end: this test then writes the demo config itself a few lines below, whereas
        // the CLI has to produce it. Claiming equivalence here is how a real defect stayed hidden —
        // seed-only returned before writing that config, so `--demo` refused to reopen a workspace
        // it had just seeded. The clean-environment step in .github/workflows/demo-smoke.yml is
        // what actually exercises the CLI contract.
        var seeder = new DemoWorkspaceSeeder(baseDataRoot);
        await seeder.SeedAsync();

        // Point a workstation host at the seeded demo root via the same generated demo config the host
        // uses, then boot it and assert the served screens are populated.
        var demoConfigPath = Path.Combine(seeder.DemoRoot, "appsettings.demo.json");
        await File.WriteAllTextAsync(
            demoConfigPath,
            $"{{\"dataRoot\":{JsonSerializer.Serialize(seeder.DemoRoot)}}}");

        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Environment.EnvironmentName = "Test";
        builder.Services.AddSingleton(new ConfigStore(demoConfigPath));
        // Keep the demo host on its intended file-backed Reporting seams even when the certification
        // process exports an ambient ledger database. Whitespace is non-null for the fallback lookup
        // and still treated as unconfigured by the composition branch.
        Environment.SetEnvironmentVariable("MERIDIAN_REPORTING_CONNECTION_STRING", " ");
        builder.Services.AddUiSharedServices(demoConfigPath);
        // The demo host's paper book and the service that opens it with the seeded holdings.
        builder.Services.AddSingleton(new PaperTradingPortfolio(100_000m));
        builder.Services.AddSingleton<IPortfolioState>(sp => sp.GetRequiredService<PaperTradingPortfolio>());
        builder.Services.AddHostedService<DemoPaperBookHostedService>();

        _app = builder.Build();
        _providerCatalogLease = ProviderCatalogTestLease.Capture(_app.Services);
        await EnsureDatabaseSchemasReadyAsync(_app.Services);
        _app.UseLoginSessionAuthentication();
        _app.MapAuthEndpoints();
        _app.MapWorkstationEndpoints(ServerJsonOptions);
        _app.MapFirstRunEndpoints();

        await _app.StartAsync();
        _client = _app.GetTestClient();
    }

    [Fact]
    public async Task TenantStartup_InspectsMigratedSchemasWithFailClosedGuardEnabled()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        _app!.Services.GetRequiredService<TenantScopeEnforcementOptions>().IsFailClosed.Should().BeTrue();
        _app.Services.GetServices<IHostedService>().OfType<TenantCutoverGuardService>()
            .Should().ContainSingle();

        var readiness = await _app.Services.GetRequiredService<ITenantCutoverReadinessCheck>()
            .InspectAsync(timeout.Token);

        readiness.IsReady.Should().BeTrue();
        readiness.Findings.Should().BeEmpty();
    }

    [Theory]
    [InlineData("/api/workstation/session")]
    [InlineData("/api/workstation/workflows/presets")]
    [InlineData("/api/workstation/settings/feature-capabilities")]
    [InlineData("/api/workstation/first-run/")]
    [InlineData(UiApiRoutes.AuthApiRoles)]
    [InlineData("/api/workstation/operator/triage")]
    [InlineData(UiApiRoutes.WorkstationOperatorPreferences)]
    [InlineData(UiApiRoutes.WorkstationOperatorScopePreference)]
    [InlineData(UiApiRoutes.WorkstationOperatorWorklists)]
    public async Task ReadOnlyDemoBootstrapRoutes_AcceptTheSeededLocalOperator(string route)
    {
        var response = await _client!.GetAsync(route);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task DemoLocalOperator_ReadsButStillCannotSavePersonalOrTriageState()
    {
        using var preferences = await _client!.PutAsync(
            UiApiRoutes.WorkstationOperatorPreferences, JsonBody("""{"preferences":{"density":"compact"}}"""));
        using var triage = await _client.PostAsync(
            "/api/workstation/operator/triage/any/actions",
            JsonBody("""{"commandId":"demo-1","action":"Acknowledge","expectedVersion":0}"""));

        preferences.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        triage.StatusCode.Should().Be(HttpStatusCode.Unauthorized);

        using var me = JsonDocument.Parse(await _client.GetStringAsync(UiApiRoutes.AuthApiMe));
        me.RootElement.GetProperty("isLocalOperator").GetBoolean().Should().BeTrue();

        // The queue must not offer actions that the host would refuse.
        using var inbox = JsonDocument.Parse(await _client.GetStringAsync("/api/workstation/operator/triage"));
        inbox.RootElement.GetProperty("persistenceAvailable").GetBoolean().Should().BeFalse();
        inbox.RootElement.GetProperty("unavailableReason").GetString().Should().StartWith("Sign in to");
    }

    [Fact]
    public async Task DemoLocalOperator_IsNotOfferedHostInvestigationsItCouldNeverSave()
    {
        // A readable list tells a client to keep investigations on the host, where this operator's
        // writes are refused. Refusing the read keeps them in the browser, where they work.
        using var list = await _client!.GetAsync(UiApiRoutes.WorkstationInvestigations);
        using var create = await _client.PostAsync(UiApiRoutes.WorkstationInvestigations, JsonBody("""{"question":"Why?"}"""));

        list.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        create.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task PortfolioScreen_ShowsTheSeededHoldingsThatSetupShows()
    {
        using var portfolio = JsonDocument.Parse(await _client!.GetStringAsync(UiApiRoutes.WorkstationPortfolio));
        var positions = portfolio.RootElement.GetProperty("positions").EnumerateArray().ToArray();

        positions.Should().HaveCount(DemoTenantBlueprint.Holdings.Count);
        foreach (var holding in DemoTenantBlueprint.Holdings)
        {
            var row = positions.Single(p => p.GetProperty("symbol").GetString() == holding.Symbol);
            row.GetProperty("currency").GetString().Should().Be(DemoTenantBlueprint.BaseCurrency);
            decimal.Parse(row.GetProperty("marketValue").GetString()!, CultureInfo.InvariantCulture).Should().Be(holding.MarketValue);
            decimal.Parse(row.GetProperty("unrealizedPnlExact").GetString()!, CultureInfo.InvariantCulture).Should().Be(holding.UnrealizedPnl);

            // A seeded price is dated, never passed off as today's market.
            row.GetProperty("markFreshness").GetProperty("observedOn").GetString().Should().StartWith("2026-01-02");
        }

        var value = portfolio.RootElement.GetProperty("metrics").EnumerateArray()
            .Single(metric => metric.GetProperty("id").GetString() == "portfolio-value").GetProperty("financialValue");
        value.GetProperty("currency").GetString().Should().Be(DemoTenantBlueprint.BaseCurrency);
        decimal.Parse(value.GetProperty("exactValue").GetString()!, CultureInfo.InvariantCulture).Should().Be(DemoTenantBlueprint.PortfolioValue);
    }

    [Theory]
    [InlineData("/api/execution/account")]
    [InlineData("/api/execution/portfolio")]
    public async Task ExecutionValues_CarryTheSamplePriceDate_NotTheReadTime(string route)
    {
        using var snapshot = JsonDocument.Parse(await _client!.GetStringAsync(route));

        snapshot.RootElement.GetProperty("asOf").GetString().Should().StartWith("2026-01-02");
    }

    [Fact]
    public async Task Setup_SaysThePortfolioDeskHoldsTheSampleHoldings()
    {
        using var completed = await _client!.PostAsync(
            "/api/workstation/first-run/complete",
            JsonBody("""{"goal":"monitor-investments","starterKitId":"personal-portfolio","dataChoice":"sample","useSampleData":true}"""));

        completed.StatusCode.Should().Be(HttpStatusCode.OK, await completed.Content.ReadAsStringAsync());
        using var status = JsonDocument.Parse(await completed.Content.ReadAsStringAsync());
        status.RootElement.GetProperty("sampleWorkspace").GetProperty("highlights").EnumerateArray()
            .Select(static item => item.GetProperty("route").GetString()).Should().Contain(DemoTenantBlueprint.PortfolioRoute);
    }

    private static StringContent JsonBody(string json) => new(json, Encoding.UTF8, "application/json");

    [Fact]
    public async Task ReconciliationBreakQueueScreen_RendersSeededCaseworkWithProvenance()
    {
        var response = await _client!.GetAsync("/api/workstation/reconciliation/break-queue");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var body = await response.Content.ReadAsStringAsync();
        body.Should().Contain("SAMPLE-BRK-001");
        body.Should().Contain(DemoTenantBlueprint.SeededSourceSystem);
    }

    [Fact]
    public async Task StrategyScreen_IsNotEmptyOrUnimplemented()
    {
        var response = await _client!.GetAsync("/api/workstation/strategy");

        response.StatusCode.Should().NotBe(HttpStatusCode.NotImplemented);
        if (response.StatusCode == HttpStatusCode.OK)
        {
            var body = await response.Content.ReadAsStringAsync();
            body.Should().Contain(DemoTenantBlueprint.StrategyName);
        }
    }

    public async Task DisposeAsync()
    {
        var cleanupErrors = new List<Exception>();

        if (_app is not null && !_appStopped)
        {
            var applicationLifetime = _app.Services.GetRequiredService<IHostApplicationLifetime>();
            try
            {
                using var stopTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
                await _app.StopAsync(stopTimeout.Token);
                _appStopped = true;
            }
            catch (Exception stopError)
            {
                if (!applicationLifetime.ApplicationStopped.IsCancellationRequested)
                {
                    throw new AggregateException(
                        "Demo smoke host did not stop; owned resources were retained.",
                        stopError);
                }

                _appStopped = true;
                cleanupErrors.Add(stopError);
            }
        }

        try
        {
            _providerCatalogLease?.Dispose();
            _providerCatalogLease = null;
        }
        catch (Exception ex)
        {
            cleanupErrors.Add(ex);
        }

        try
        {
            _client?.Dispose();
            _client = null;
        }
        catch (Exception ex)
        {
            cleanupErrors.Add(ex);
        }

        if (_app is not null)
        {
            try
            {
                await _app.DisposeAsync();
                _app = null;
            }
            catch (Exception ex)
            {
                cleanupErrors.Add(ex);
            }
        }

        for (var index = _databaseSchemaScopes.Count - 1; index >= 0; index--)
        {
            try
            {
                await _databaseSchemaScopes[index].DisposeAsync();
                _databaseSchemaScopes.RemoveAt(index);
            }
            catch (Exception ex)
            {
                cleanupErrors.Add(ex);
            }
        }

        try
        {
            _env.Restore();
        }
        catch (Exception ex)
        {
            cleanupErrors.Add(ex);
        }

        if (_tempRoot is not null && Directory.Exists(_tempRoot))
        {
            try
            {
                Directory.Delete(_tempRoot, recursive: true);
                _tempRoot = null;
            }
            catch (Exception ex)
            {
                cleanupErrors.Add(ex);
            }
        }

        if (cleanupErrors.Count > 0)
        {
            throw new AggregateException("Demo workspace cleanup failed.", cleanupErrors);
        }
    }

    private async Task ConfigureIsolatedDatabaseSchemasAsync()
    {
        await AddDatabaseSchemaScopeAsync(
            "MERIDIAN_LEDGER_CONNECTION_STRING",
            "MERIDIAN_LEDGER_SCHEMA",
            "demo_ledger");
        await AddDatabaseSchemaScopeAsync(
            "MERIDIAN_ASSET_OPERATIONS_CONNECTION_STRING",
            "MERIDIAN_ASSET_OPERATIONS_SCHEMA",
            "demo_asset_ops");
        await AddDatabaseSchemaScopeAsync(
            "MERIDIAN_DIRECT_LENDING_CONNECTION_STRING",
            "MERIDIAN_DIRECT_LENDING_SCHEMA",
            "demo_direct_lending",
            "MERIDIAN_SECURITY_MASTER_CONNECTION_STRING");
        await AddDatabaseSchemaScopeAsync(
            "MERIDIAN_FUND_ACCOUNTS_CONNECTION_STRING",
            "MERIDIAN_FUND_ACCOUNTS_SCHEMA",
            "demo_fund_accounts");
        await AddDatabaseSchemaScopeAsync(
            "MERIDIAN_FUND_STRUCTURE_CONNECTION_STRING",
            "MERIDIAN_FUND_STRUCTURE_SCHEMA",
            "demo_fund_structure");
        await AddDatabaseSchemaScopeAsync(
            "MERIDIAN_REPORTING_CONNECTION_STRING",
            "MERIDIAN_REPORTING_SCHEMA",
            "demo_reporting",
            "MERIDIAN_LEDGER_CONNECTION_STRING");
        await AddDatabaseSchemaScopeAsync(
            "MERIDIAN_SCOPED_ACCESS_CONNECTION_STRING",
            "MERIDIAN_SCOPED_ACCESS_SCHEMA",
            "demo_scoped_access");
        await AddDatabaseSchemaScopeAsync(
            "MERIDIAN_SECURITY_MASTER_CONNECTION_STRING",
            "MERIDIAN_SECURITY_MASTER_SCHEMA",
            "demo_security");
        await AddDatabaseSchemaScopeAsync(
            "MERIDIAN_BANKING_CONNECTION_STRING",
            "MERIDIAN_BANKING_SCHEMA",
            "demo_banking");
        await AddDatabaseSchemaScopeAsync(
            "MERIDIAN_MONEY_MARKET_CONNECTION_STRING",
            "MERIDIAN_MONEY_MARKET_SCHEMA",
            "demo_money_market");
    }

    private async Task EnsureDatabaseSchemasReadyAsync(IServiceProvider services)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        var ct = timeout.Token;
        var readiness = services.GetRequiredService<DatabaseMigrationReadinessReceipt>();

        // Schema scopes reserve names; they do not create tables. This direct TestServer host
        // does not run HostStartup's database initialization, even when ambient certification
        // connections select PostgreSQL adapters. Migrate the registered fixture schemas in
        // production dependency order before the unchanged tenant-startup guard inspects them.
        if (services.GetService<LedgerMigrationRunner>() is { } ledger)
        {
            await ledger.EnsureMigratedAsync(ct);
            readiness.MarkLedgerReady();
        }
        if (services.GetService<SecurityMasterMigrationRunner>() is not null)
        {
            var securityMaster = services.GetRequiredService<Meridian.Contracts.SecurityMaster.SecurityMasterOptions>();
            var scope = _databaseSchemaScopes.Single(item =>
                string.Equals(item.Schema, securityMaster.Schema, StringComparison.Ordinal));
            await scope.InitializeOwnedSchemaAsync(
                (server, _, cancellationToken) => SecurityMasterTestCapabilityFloor.InitializeAndActivateAsync(
                    server, securityMaster, cancellationToken), ct);
        }
        if (services.GetService<DirectLendingMigrationRunner>() is { } directLending)
            await directLending.EnsureMigratedAsync(ct);
        if (services.GetService<AssetOperationsMigrationRunner>() is { } assetOperations)
            await assetOperations.EnsureMigratedAsync(ct);

        // This fixture seeds file-backed demo records, not legacy customer snapshots for a
        // database cutover. Run schema-only migrations here: the production startup helpers
        // also import those files as unattributed legacy data, which correctly refuses strict
        // tenant startup until a reviewed backfill. Never bypass that guard for demo tests.
        if (services.GetService<FundAccountStoreOptions>() is { } fundAccounts)
        {
            await new FundAccountMigrationRunner(fundAccounts).EnsureMigratedAsync(ct);
            readiness.MarkFundAccountsReady();
        }
        if (services.GetService<FundStructureStoreOptions>() is { } fundStructure)
        {
            await new FundStructureMigrationRunner(fundStructure).EnsureMigratedAsync(ct);
            readiness.MarkFundStructureReady();
        }
        if (services.GetService<BankingStoreOptions>() is { } banking)
            await new BankingMigrationRunner(banking).EnsureMigratedAsync(ct);
        if (services.GetService<MoneyMarketStoreOptions>() is { } moneyMarket)
            await new MoneyMarketMigrationRunner(moneyMarket).EnsureMigratedAsync(ct);
    }

    private async Task AddDatabaseSchemaScopeAsync(
        string connectionStringEnvironmentVariable,
        string schemaEnvironmentVariable,
        string schemaPrefix,
        string? fallbackConnectionStringEnvironmentVariable = null)
    {
        var scope = await PostgresTestSchemaEnvironmentScope.CreateIfConfiguredAsync(
            connectionStringEnvironmentVariable,
            schemaEnvironmentVariable,
            schemaPrefix,
            fallbackConnectionStringEnvironmentVariable);
        if (scope is not null)
        {
            _databaseSchemaScopes.Add(scope);
        }
    }

    private sealed class EnvironmentSnapshot
    {
        private readonly Dictionary<string, string?> _values = new(StringComparer.Ordinal);

        public void Capture(params string[] names)
        {
            foreach (var name in names)
            {
                _values[name] = Environment.GetEnvironmentVariable(name);
            }
        }

        public void Restore()
        {
            foreach (var pair in _values)
            {
                Environment.SetEnvironmentVariable(pair.Key, pair.Value);
            }
        }
    }
}

[Trait("Category", "Integration")]
[Collection("Sequential")]
public sealed class DemoWorkspaceSmokeFixtureLifecycleTests
{
    [Fact]
    public async Task Dispose_StopsHostClearsOwnedCatalogAndRestoresDedicatedConnections()
    {
        var originalCatalogProvider = ProviderCatalog.RuntimeCatalogProvider;
        var originalCatalogEntryProvider = ProviderCatalog.RuntimeCatalogEntryProvider;
        var originalReportingConnection =
            Environment.GetEnvironmentVariable("MERIDIAN_REPORTING_CONNECTION_STRING");
        var originalDirectLendingConnection =
            Environment.GetEnvironmentVariable("MERIDIAN_DIRECT_LENDING_CONNECTION_STRING");
        var originalTenantEnforcement =
            Environment.GetEnvironmentVariable(TenantScopeEnforcementOptions.EnvironmentVariable);
        var fixture = new DemoWorkspaceSmokeTests();

        try
        {
            await fixture.InitializeAsync();
            Environment.GetEnvironmentVariable("MERIDIAN_REPORTING_CONNECTION_STRING")
                .Should().Be(" ");
            Environment.GetEnvironmentVariable(TenantScopeEnforcementOptions.EnvironmentVariable)
                .Should().Be("fail-closed");

            await fixture.DisposeAsync();

            ProviderCatalog.RuntimeCatalogProvider.Should().BeNull();
            ProviderCatalog.RuntimeCatalogEntryProvider.Should().BeNull();
            var readCatalog = () => ProviderCatalog.GetAll();
            readCatalog.Should().NotThrow();
            Environment.GetEnvironmentVariable("MERIDIAN_REPORTING_CONNECTION_STRING")
                .Should().Be(originalReportingConnection);
            Environment.GetEnvironmentVariable("MERIDIAN_DIRECT_LENDING_CONNECTION_STRING")
                .Should().Be(originalDirectLendingConnection);
            Environment.GetEnvironmentVariable(TenantScopeEnforcementOptions.EnvironmentVariable)
                .Should().Be(originalTenantEnforcement);
        }
        finally
        {
            await fixture.DisposeAsync();
            ProviderCatalog.RuntimeCatalogProvider = originalCatalogProvider;
            ProviderCatalog.RuntimeCatalogEntryProvider = originalCatalogEntryProvider;
            Environment.SetEnvironmentVariable(
                "MERIDIAN_REPORTING_CONNECTION_STRING",
                originalReportingConnection);
            Environment.SetEnvironmentVariable(
                "MERIDIAN_DIRECT_LENDING_CONNECTION_STRING",
                originalDirectLendingConnection);
        }
    }
}
