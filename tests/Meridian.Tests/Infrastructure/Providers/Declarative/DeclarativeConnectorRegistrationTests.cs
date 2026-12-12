using System.Diagnostics;
using FluentAssertions;
using Meridian.Core.Config;
using Meridian.Infrastructure.Adapters.Core;
using Meridian.Infrastructure.Adapters.Declarative;
using Microsoft.Extensions.DependencyInjection;
using Xunit;
using static Meridian.Tests.Infrastructure.Providers.Declarative.DeclarativeConnectorFixtures;

namespace Meridian.Tests.Infrastructure.Providers.Declarative;

/// <summary>
/// Registration, identity and lifecycle of configuration-only providers, and their consumption by
/// the existing backfill provider factory and composite failover without provider-specific code.
/// </summary>
public sealed class DeclarativeConnectorRegistrationTests : IDisposable
{
    private static readonly DateOnly From = new(2026, 1, 5);
    private static readonly DateOnly To = new(2026, 1, 9);
    private readonly string _root = Path.Combine(Path.GetTempPath(), "meridian-declarative", Guid.NewGuid().ToString("N"));

    public DeclarativeConnectorRegistrationTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        try
        {
            Directory.Delete(_root, recursive: true);
        }
        catch (IOException)
        {
        }
    }

    [Fact]
    public void HundredInstances_RegisterWithoutOpeningConnectionsOrReadingSecrets()
    {
        var handlersCreated = 0;
        var secretsRead = 0;
        var secrets = new CountingSecretResolver(() => Interlocked.Increment(ref secretsRead));
        using var handler = StubHandler.Json(GoodPage);
        using var runtime = new DeclarativeConnectorRuntime(secrets, _ =>
        {
            Interlocked.Increment(ref handlersCreated);
            return handler;
        }, enableResilience: false);
        var instances = Enumerable.Range(0, 100).Select(i => Instance($"acme-{i:000}", priority: 100 + i)).ToArray();

        var watch = Stopwatch.StartNew();
        var report = runtime.Discover(instances, Definitions(("acme.json", AcmeDefinition)));
        watch.Stop();

        report.Instances.Should().HaveCount(100);
        report.Failures.Should().BeEmpty();
        report.Instances.Select(i => i.Provenance.InstanceId).Should().OnlyHaveUniqueItems();
        handlersCreated.Should().Be(0);
        secretsRead.Should().Be(0);
        handler.Requests.Should().BeEmpty();
        watch.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(5), "discovery is validation only");

        var providers = report.Instances.Select(d => runtime.Activate(d, out _)!).ToArray();
        handlersCreated.Should().Be(1, "instances of one provider share a pooled handler");
        handler.Requests.Should().BeEmpty("activation does not connect");
        foreach (var provider in providers)
            provider.Dispose();
    }

    [Fact]
    public void DuplicateInstanceIdentity_RejectsEveryDuplicate()
    {
        using var runtime = Runtime(StubHandler.Json(GoodPage), ("acme-api-key", "k"));

        var report = runtime.Discover(
            [Instance("acme-us"), Instance("ACME-US", priority: 1), Instance("acme-eu")],
            Definitions(("acme.json", AcmeDefinition)));

        report.Instances.Select(i => i.Provenance.InstanceId).Should().Equal("acme-eu");
        report.Failures.Should().HaveCount(2).And.OnlyContain(f => f.Diagnostics.Any(d => d.Code == "duplicate-instance"));
    }

    [Theory]
    [InlineData("yahoo", "reserved-identifier")]
    [InlineData("composite", "reserved-identifier")]
    [InlineData("Acme US", "invalid-identifier")]
    public void InstanceIdentity_CannotImpersonateBuiltInProviders(string instanceId, string code)
    {
        using var runtime = Runtime(StubHandler.Json(GoodPage), ("acme-api-key", "k"));

        var report = runtime.Discover([Instance(instanceId)], Definitions(("acme.json", AcmeDefinition)));

        report.Instances.Should().BeEmpty();
        report.Failures.Single().Diagnostics.Should().Contain(d => d.Code == code);
    }

    [Fact]
    public void InvalidOrMissingDefinition_IsIsolatedToItsInstance()
    {
        using var runtime = Runtime(StubHandler.Json(GoodPage), ("acme-api-key", "k"));
        var broken = AcmeDefinition.Replace("\"priceBasis\": \"raw\"", "\"priceBasis\": \"unknown\"");

        var report = runtime.Discover(
            [Instance("acme-ok"), Instance("acme-broken", definitionPath: "broken.json"), Instance("acme-missing", definitionPath: "missing.json")],
            Definitions(("acme.json", AcmeDefinition), ("broken.json", broken)));

        report.Instances.Select(i => i.Provenance.InstanceId).Should().Equal("acme-ok");
        report.Failures.Should().ContainSingle(f => f.InstanceId == "acme-broken")
            .Which.Diagnostics.Should().Contain(d => d.Code == "undeclared-price-basis" && d.Path == "historicalBars.semantics.priceBasis");
        report.Failures.Should().ContainSingle(f => f.InstanceId == "acme-missing")
            .Which.Diagnostics.Should().Contain(d => d.Code == "definition-unreadable");
    }

    [Fact]
    public void MissingSecret_LeavesTheInstanceUnactivated_AndNamesWhereToSupplyIt()
    {
        using var runtime = Runtime(StubHandler.Json(GoodPage));

        var (providers, report) = runtime.CreateProviders([Instance("acme-us", "acme-prod-key")],
            readDefinition: Definitions(("acme.json", AcmeDefinition)));

        providers.Should().BeEmpty();
        report.Failures.Single().Diagnostics.Should().ContainSingle(d => d.Code == "missing-secret")
            .Which.Message.Should().Contain("TEST_SECRET[acme-prod-key]");
    }

    [Fact]
    public void DisabledInstance_IsExcludedFromNewRequestsButStillAccountedFor()
    {
        using var runtime = Runtime(StubHandler.Json(GoodPage), ("acme-api-key", "k"));

        var (providers, report) = runtime.CreateProviders([Instance("acme-us"), Instance("acme-old", enabled: false)],
            readDefinition: Definitions(("acme.json", AcmeDefinition)));

        providers.Select(p => p.Name).Should().Equal("acme-us");
        report.DisabledInstanceIds.Should().Equal("acme-old");
        foreach (var provider in providers)
            provider.Dispose();
    }

    [Fact]
    public void ConflictingSharedBudget_IsRejectedExplicitly()
    {
        var other = AcmeDefinition.Replace("\"requests\": 1000", "\"requests\": 5");
        using var runtime = Runtime(StubHandler.Json(GoodPage), ("acme-api-key", "k"));

        var (providers, report) = runtime.CreateProviders(
            [Instance("acme-a"), Instance("acme-b", definitionPath: "other.json")],
            readDefinition: Definitions(("acme.json", AcmeDefinition), ("other.json", other)));

        providers.Select(p => p.Name).Should().Equal("acme-a");
        report.Failures.Single().Diagnostics.Should().ContainSingle(d => d.Code == "conflicting-shared-budget");
        foreach (var provider in providers)
            provider.Dispose();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ConfigurationOnlyProvider_IsServedByTheExistingFactoryAndCompositeFailover(bool invalidContinuation)
    {
        // A previously unknown provider is added purely through files and configuration.
        var definitionPath = Path.Combine(_root, "acme.json");
        await File.WriteAllTextAsync(definitionPath, AcmeDefinition);
        var config = ConfigWith(
            new DeclarativeConnectorInstanceConfig("acme-sandbox", definitionPath, Priority: 1, SecretReference: "acme-sandbox-key",
                Environment: "sandbox", BaseUrlOverride: "https://sandbox.acme.example"),
            new DeclarativeConnectorInstanceConfig("acme-us", definitionPath, Priority: 2, SecretReference: "acme-prod-key"),
            new DeclarativeConnectorInstanceConfig("acme-disabled", definitionPath, Enabled: false));
        var refusedPage = invalidContinuation
            ? GoodPage.Replace("\"next\":null", "\"next\":true", StringComparison.Ordinal)
            : "{\"error\":\"maintenance\"}";
        using var handler = new StubHandler(r => r.RequestUri!.Host.StartsWith("sandbox", StringComparison.Ordinal)
            ? StubHandler.Ok(refusedPage)
            : StubHandler.Ok(GoodPage));
        using var services = Services(handler, ("acme-sandbox-key", "sbx"), ("acme-prod-key", "prd"));
        var factory = new ProviderFactory(config, new EnvironmentCredentialResolver(), services: services);

        var declarative = factory.CreateBackfillProviders().OfType<DeclarativeHistoricalDataProvider>().ToList();

        declarative.Select(p => p.Name).Should().Equal("acme-sandbox", "acme-us");
        factory.LastDeclarativeConnectorReport.DisabledInstanceIds.Should().Equal("acme-disabled");
        using var composite = new CompositeHistoricalDataProvider(declarative);
        var bars = await composite.GetDailyBarsAsync("AAPL", From, To);

        bars.Should().HaveCount(2).And.OnlyContain(b => b.Source == "acme-us" && b.PriceBasis == Meridian.Contracts.Domain.Models.HistoricalPriceBasis.Raw);
        handler.Requests.Select(r => r.Uri.Host).Should().Equal("sandbox.acme.example", "api.acme.example");
    }

    [Fact]
    public async Task Restart_RestoresTheSameInstanceIdentityAndRevision_AndEditsProduceANewRevision()
    {
        var definitionPath = Path.Combine(_root, "acme.json");
        await File.WriteAllTextAsync(definitionPath, AcmeDefinition);
        var config = ConfigWith(new DeclarativeConnectorInstanceConfig("acme-us", definitionPath, SecretReference: "acme-prod-key"));

        DeclarativeConnectorProvenance Start()
        {
            using var handler = StubHandler.Json(GoodPage);
            using var services = Services(handler, ("acme-prod-key", "prd"));
            var provider = new ProviderFactory(config, new EnvironmentCredentialResolver(), services: services)
                .CreateBackfillProviders().OfType<DeclarativeHistoricalDataProvider>().Single();
            using (provider)
                return provider.Provenance;
        }

        var first = Start();
        var second = Start();
        await File.WriteAllTextAsync(definitionPath, AcmeDefinition.Replace("\"connectorVersion\": \"1.0.0\"", "\"connectorVersion\": \"1.1.0\""));
        var edited = Start();

        second.Should().Be(first);
        edited.InstanceId.Should().Be(first.InstanceId);
        edited.DefinitionRevision.Should().NotBe(first.DefinitionRevision);
        edited.ConnectorVersion.Should().Be("1.1.0");
    }

    [Fact]
    public async Task ConcurrentFailuresOfManyInstances_DoNotAffectAHealthyInstance()
    {
        using var handler = new StubHandler(r => r.Headers.Authorization?.Parameter == "good"
            ? StubHandler.Ok(GoodPage)
            : new HttpResponseMessage(System.Net.HttpStatusCode.InternalServerError));
        var secrets = Enumerable.Range(0, 20).Select(i => ($"bad-{i}", $"bad-{i}")).Append(("good-key", "good")).ToArray();
        using var runtime = Runtime(handler, secrets);
        var (providers, report) = runtime.CreateProviders(
            Enumerable.Range(0, 20).Select(i => Instance($"acme-bad-{i}", $"bad-{i}")).Append(Instance("acme-good", "good-key")),
            readDefinition: Definitions(("acme.json", AcmeDefinition)));
        report.Failures.Should().BeEmpty();

        var outcomes = await Task.WhenAll(providers.Select(async p =>
        {
            try
            {
                return (p.Name, Count: (await p.GetDailyBarsAsync("AAPL", From, To)).Count);
            }
            catch (HttpRequestException)
            {
                return (p.Name, Count: -1);
            }
        }));

        outcomes.Single(o => o.Name == "acme-good").Count.Should().Be(2);
        outcomes.Where(o => o.Name != "acme-good").Should().OnlyContain(o => o.Count == -1);
        foreach (var provider in providers)
            provider.Dispose();
    }

    private static AppConfig ConfigWith(params DeclarativeConnectorInstanceConfig[] instances)
        => new() { Backfill = new BackfillConfig(DeclarativeConnectors: instances) };

    private static ServiceProvider Services(StubHandler handler, params (string Reference, string Value)[] secrets)
        => new ServiceCollection()
            .AddSingleton(new DeclarativeConnectorRuntime(
                new DictionarySecretResolver(secrets.ToDictionary(s => s.Reference, s => s.Value)),
                _ => new NonDisposingHandler(handler),
                enableResilience: false))
            .BuildServiceProvider();

    private sealed class CountingSecretResolver(Action onRead) : IDeclarativeConnectorSecretResolver
    {
        public string? Resolve(string secretReference)
        {
            onRead();
            return "x";
        }

        public string Describe(string secretReference) => secretReference;
    }

    /// <summary>Lets several runtimes share one stub transport without disposing it.</summary>
    private sealed class NonDisposingHandler(HttpMessageHandler inner) : DelegatingHandler(inner)
    {
        // The shared stub outlives each runtime; never dispose the inner handler.
        protected override void Dispose(bool disposing) => base.Dispose(disposing: false);
    }
}
