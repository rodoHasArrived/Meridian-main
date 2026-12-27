using System.Text.Json;
using Meridian.Application.Composition;
using Meridian.Application.Monitoring;
using Meridian.Application.Pipeline;
using Meridian.Application.UI;
using Meridian.Contracts.Api;
using Meridian.Contracts.Domain.Models;
using Meridian.Contracts.Monitoring;
using Meridian.Contracts.Pipeline;
using Meridian.Identity;
using Meridian.Identity.Auth;
using Meridian.Infrastructure;
using Meridian.Infrastructure.Adapters.Core;
using Meridian.Infrastructure.Adapters.Failover;
using Meridian.Infrastructure.Adapters.Synthetic;
using Meridian.Rehearsal.Tests.Evidence;
using Meridian.Rehearsal.Tests.Scenarios;
using Meridian.Storage.FundAccounts;
using Meridian.Storage.FundStructure;
using Meridian.Storage.Ledger;
using Meridian.TestSupport;
using Meridian.Ui.Shared.Endpoints;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Time.Testing;

namespace Meridian.Rehearsal.Tests.Hosting;

/// <summary>
/// An in-process host with the production service graph over PostgreSQL and every shared route
/// mapped. Each host owns fresh ledger, fund-structure and fund-account schemas, a scenario clock, and one
/// client per actor. Authentication is replaced by a header that names the scenario actor;
/// authorization, maker-checker rules and posting controls are the production ones.
/// </summary>
public sealed class RehearsalHost : IAsyncDisposable
{
    public const string Tenant = "rehearsal-tenant";
    public const string Company = "rehearsal-company";
    private const string ActorHeader = "X-Rehearsal-Actor";

    private readonly PostgresTestServer _postgres;
    private readonly WebApplication _app;
    private readonly string _root;
    private readonly IReadOnlyDictionary<string, UserPermission> _actors;

    private RehearsalHost(PostgresTestServer postgres, WebApplication app, string root, FakeTimeProvider clock,
        IReadOnlyDictionary<string, UserPermission> actors)
    {
        _postgres = postgres;
        _app = app;
        _root = root;
        Clock = clock;
        _actors = actors;
    }

    public FakeTimeProvider Clock { get; }

    public IServiceProvider Services => _app.Services;

    /// <summary>The first declared actor allowed to read the ledger audit-integrity report.</summary>
    public string AuditActor
        => _actors.OrderBy(static a => a.Key, StringComparer.Ordinal).FirstOrDefault(static a => a.Value.HasFlag(UserPermission.AdminMaintenance)).Key
           ?? throw new InvalidOperationException("No scenario actor holds AdminMaintenance, so the audit-integrity report cannot be read.");

    public static async Task<RehearsalHost> StartAsync(RehearsalScenario scenario, CancellationToken ct)
    {
        var actors = new Dictionary<string, UserPermission>(StringComparer.Ordinal);
        foreach (var (actor, names) in scenario.Actors)
        {
            if (!RolePermissions.TryParsePermissionNames(names, out var permissions, out var unknown) || permissions == UserPermission.None)
                throw new InvalidOperationException($"Scenario '{scenario.Id}' actor '{actor}' has unknown permissions: {string.Join(", ", unknown ?? [])}.");
            actors[actor] = permissions;
        }

        var postgres = await PostgresTestServer.CreateAsync(RehearsalDatabaseTheoryAttribute.ConnectionStringVariable, ct: ct).ConfigureAwait(false);
        var root = Directory.CreateTempSubdirectory("meridian-rehearsal-").FullName;
        WebApplication? app = null;
        try
        {
            var dataRoot = Path.Combine(root, "data");
            var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["MDC_AUTH_MODE"] = "optional",
                ["MDC_DISABLE_RATE_LIMIT"] = "true",
                ["DOTNET_ENVIRONMENT"] = "Test",
                ["ASPNETCORE_ENVIRONMENT"] = "Test",
                ["MERIDIAN_LEDGER_CONNECTION_STRING"] = postgres.ConnectionString,
                ["MERIDIAN_LEDGER_SCHEMA"] = postgres.CreateSchemaName("rehearsal_ledger"),
                ["MERIDIAN_FUND_STRUCTURE_CONNECTION_STRING"] = postgres.ConnectionString,
                ["MERIDIAN_FUND_STRUCTURE_SCHEMA"] = postgres.CreateSchemaName("rehearsal_structure"),
                ["MERIDIAN_FUND_ACCOUNTS_CONNECTION_STRING"] = postgres.ConnectionString,
                ["MERIDIAN_FUND_ACCOUNTS_SCHEMA"] = postgres.CreateSchemaName("rehearsal_accounts"),
                ["MERIDIAN_DATA_UPLOAD_ROOT"] = Path.Combine(dataRoot, "data-uploads"),
            }).Build();

            var configPath = Path.Combine(root, "appsettings.json");
            await File.WriteAllTextAsync(configPath, JsonSerializer.Serialize(new { DataRoot = dataRoot, Compress = false }), ct).ConfigureAwait(false);

            var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = "Test", ContentRootPath = root, Args = [] });
            builder.WebHost.UseTestServer();
            builder.Configuration.Sources.Clear();
            builder.Configuration.AddConfiguration(configuration);

            var clock = new FakeTimeProvider(scenario.Clock.Start);
            builder.Services.AddSingleton<TimeProvider>(clock);
            builder.Services.AddSingleton(new AuthenticationConfiguration(configuration));
            builder.Services.AddSingleton(new Meridian.Ui.Shared.Services.ConfigStore(configPath));
            var statusHandlers = StatusHandlers();
            builder.Services.AddUiSharedServices(statusHandlers, configPath, configuration);
            builder.Services.Replace(ServiceDescriptor.Singleton(new StreamingFailoverRegistry()));
            builder.Services.RemoveAll<ProviderRegistry>();
            builder.Services.AddSingleton(_ =>
            {
                var registry = new ProviderRegistry();
                registry.Register(new NoOpMarketDataClient(), priorityOverride: 100);
                registry.Register(new SyntheticHistoricalDataProvider(), priorityOverride: 10);
                return registry;
            });
            builder.Services.RemoveAll<IProviderCatalog>();
            builder.Services.AddSingleton<IProviderCatalog>(services =>
            {
                var registry = services.GetRequiredService<ProviderRegistry>();
                return new RuntimeProviderCatalog(registry.GetProviderCatalog, registry.GetProviderCatalogEntry);
            });
            // Background workers act on real timers or on the scenario clock and would race the
            // steps. The scenario triggers the same work explicitly, so every run takes one path.
            builder.Services.RemoveAll<IHostedService>();

            app = builder.Build();

            await app.Services.GetRequiredService<LedgerMigrationRunner>().EnsureMigratedAsync(ct).ConfigureAwait(false);
            await new FundAccountMigrationRunner(app.Services.GetRequiredService<FundAccountStoreOptions>()).EnsureMigratedAsync(ct).ConfigureAwait(false);
            await new FundStructureMigrationRunner(app.Services.GetRequiredService<FundStructureStoreOptions>()).EnsureMigratedAsync(ct).ConfigureAwait(false);

            app.Use(async (context, next) =>
            {
                if (context.Request.Headers.TryGetValue(ActorHeader, out var actor) && actors.TryGetValue(actor.ToString(), out var permissions))
                {
                    context.Items[LoginSessionMiddleware.CurrentUserKey] = actor.ToString();
                    context.Items[LoginSessionMiddleware.CurrentUserPermissionsKey] = permissions;
                    context.Items[LoginSessionMiddleware.CurrentTenantIdKey] = Tenant;
                    context.Items[LoginSessionMiddleware.CurrentUserCompanyIdKey] = Company;
                }

                await next(context);
            });
            app.UseMutationAuthorizationGuard();
            app.MapUiEndpointsWithStatus(statusHandlers);
            await app.StartAsync(ct).ConfigureAwait(false);
            return new(postgres, app, root, clock, actors);
        }
        catch
        {
            if (app is not null)
                await app.DisposeAsync().ConfigureAwait(false);
            await postgres.DisposeAsync().ConfigureAwait(false);
            TryDelete(root);
            throw;
        }
    }

    /// <summary>A client whose requests run as the named scenario actor.</summary>
    public HttpClient ClientFor(string actor)
    {
        if (!_actors.ContainsKey(actor))
            throw new InvalidOperationException($"Actor '{actor}' is not declared by the scenario.");
        var client = _app.GetTestClient();
        client.DefaultRequestHeaders.Add(ActorHeader, actor);
        return client;
    }

    /// <summary>Reads the ledger audit-integrity report through its route as an actor allowed to see it.</summary>
    public async Task<RehearsalEndState> ReadEndStateAsync(string actor, CancellationToken ct)
    {
        using var response = await ClientFor(actor).GetAsync("/api/ledger/audit-integrity", ct).ConfigureAwait(false);
        var body = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            using var failure = JsonDocument.Parse(JsonSerializer.Serialize(new { status = (int)response.StatusCode, body }));
            return new(false, failure.RootElement.Clone(), []);
        }

        using var document = JsonDocument.Parse(body);
        var verified = document.RootElement.TryGetProperty("allVerified", out var all) && all.ValueKind == JsonValueKind.True;
        return new(verified, document.RootElement.Clone(), []);
    }

    public async ValueTask DisposeAsync()
    {
        await _app.StopAsync().ConfigureAwait(false);
        await _app.DisposeAsync().ConfigureAwait(false);
        await _postgres.DisposeAsync().ConfigureAwait(false);
        TryDelete(_root);
    }

    private static void TryDelete(string directory)
    {
        try
        {
            if (Directory.Exists(directory))
                Directory.Delete(directory, recursive: true);
        }
        catch (IOException)
        {
        }
    }

    private static StatusEndpointHandlers StatusHandlers()
        => new(
            () => new MetricsSnapshot(0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, DateTimeOffset.UnixEpoch),
            () => new PipelineStatistics(0, 0, 0, 0, 0, 0, 0, 0, TimeSpan.Zero, DateTimeOffset.UnixEpoch),
            static () => Array.Empty<DepthIntegrityEvent>());
}
