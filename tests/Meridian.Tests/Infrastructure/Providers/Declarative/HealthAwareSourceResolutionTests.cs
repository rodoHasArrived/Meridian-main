using System.Net;
using FluentAssertions;
using Meridian.Application.Backfill;
using Meridian.Contracts.Domain.Models;
using Meridian.Infrastructure.Adapters.Core;
using Meridian.Infrastructure.Adapters.Declarative;
using Meridian.ProviderSdk;
using Meridian.ProviderSdk.Declarative;
using Meridian.Storage.Integrations;
using Microsoft.Extensions.Time.Testing;
using Xunit;
using static Meridian.Tests.Infrastructure.Providers.Declarative.DeclarativeConnectorFixtures;

namespace Meridian.Tests.Infrastructure.Providers.Declarative;

/// <summary>
/// Observed health from retained acquisition receipts orders eligible sources. It never makes an
/// incompatible source eligible, never excludes a compatible one, and never reorders pinned sources.
/// </summary>
[Trait("Category", "Unit")]
public sealed class HealthAwareSourceResolutionTests : IDisposable
{
    private static readonly DateOnly From = new(2026, 1, 5);
    private static readonly DateOnly To = new(2026, 1, 9);
    private readonly string _root = Path.Combine(Path.GetTempPath(), "meridian-health-routing", Guid.NewGuid().ToString("N"));
    private readonly FakeTimeProvider _clock = new(new DateTimeOffset(2026, 1, 10, 22, 0, 0, TimeSpan.Zero));

    public HealthAwareSourceResolutionTests() => Directory.CreateDirectory(_root);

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

    private static HistoricalSourceCandidate Candidate(string id, int priority, string? health = null,
        HistoricalPriceBasis basis = HistoricalPriceBasis.Raw)
        => new(id, "declarative", "active", priority, basis, "USD", ["US"], null, Health: health,
            HealthDetail: health is null ? null : $"{health}-signal: synthetic");

    [Fact]
    public void Health_OrdersEligibleSources_WithoutExcludingAny()
    {
        var decision = HistoricalSourceResolver.Resolve(
            new HistoricalSourceRequirement("AAPL", From, To, HistoricalPriceBasis.Raw, "USD"),
            [Candidate("failing-1", 1, "failing"), Candidate("degraded-2", 2, "degraded"), Candidate("healthy-3", 3, "healthy"), Candidate("unassessed-4", 4)]);

        decision.EligibleInOrder.Should().Equal("healthy-3", "unassessed-4", "degraded-2", "failing-1");
        decision.Evaluations.Should().OnlyContain(e => e.Eligible, "a compatible source is never excluded because of past failures");
        Finding(decision, "failing-1").Code.Should().Be("source-failing");
        Finding(decision, "failing-1").Detail.Should().Contain("failing-signal: synthetic");
        Finding(decision, "degraded-2").Code.Should().Be("source-degraded");
        Finding(decision, "failing-1").Blocking.Should().BeFalse();
    }

    [Fact]
    public void Health_NeverMakesAnIncompatibleSourceEligible()
    {
        var decision = HistoricalSourceResolver.Resolve(
            new HistoricalSourceRequirement("AAPL", From, To, HistoricalPriceBasis.Raw, "USD"),
            [Candidate("healthy-adjusted", 1, "healthy", HistoricalPriceBasis.FullyAdjusted), Candidate("failing-raw", 2, "failing")]);

        decision.EligibleInOrder.Should().Equal("failing-raw");
        decision.Evaluations.Single(e => e.SourceId == "healthy-adjusted").Findings.Should().Contain(f => f.Code == "price-basis-mismatch" && f.Blocking);
    }

    [Fact]
    public void PinnedOrder_IsNeverChangedByHealth()
    {
        var decision = HistoricalSourceResolver.Resolve(
            new HistoricalSourceRequirement("AAPL", From, To, HistoricalPriceBasis.Raw, "USD", PinnedSources: ["failing-1", "healthy-2"]),
            [Candidate("failing-1", 1, "failing"), Candidate("healthy-2", 2, "healthy")]);

        decision.EligibleInOrder.Should().Equal("failing-1", "healthy-2");
        Finding(decision, "failing-1").Code.Should().Be("source-failing-pinned");
    }

    [Fact]
    public void WithHealth_IgnoresAnAssessmentOfAnotherSource()
    {
        var assessment = DeclarativeInstanceHealth.Assess("other", [], _clock.GetUtcNow());

        Candidate("mine", 1).WithHealth(assessment).Health.Should().BeNull();
        Candidate("other", 1).WithHealth(assessment).Health.Should().Be("no-evidence");
    }

    [Fact]
    public async Task FailingInstance_IsTriedAfterAHealthyOne_OnTheNextRun_AndStillServesAsLastResort()
    {
        var store = new FileDeclarativeConnectorEvidenceStore(_root);
        var primaryDown = true;
        var handler = new StubHandler(request => request.RequestUri!.Host == "primary.acme.example" && primaryDown
            ? new HttpResponseMessage(HttpStatusCode.ServiceUnavailable)
            : StubHandler.Ok(GoodPage));
        using var runtime = new DeclarativeConnectorRuntime(new DictionarySecretResolver(new Dictionary<string, string> { ["acme-api-key"] = "k" }),
            _ => handler, timeProvider: _clock, enableResilience: false, evidence: store);
        var configured = new[]
        {
            Instance("acme-primary", "acme-api-key", priority: 10, baseUrlOverride: "https://primary.acme.example"),
            Instance("acme-backup", "acme-api-key", priority: 20, baseUrlOverride: "https://backup.acme.example")
        };
        var definitions = Definitions(("acme.json", AcmeDefinition));
        var (providers, _) = runtime.CreateProviders(configured, readDefinition: definitions);
        try
        {
            var requirement = new HistoricalSourceRequirement("AAPL", From, To, HistoricalPriceBasis.Raw, "USD");

            // Run 1: no evidence yet, so priority decides; the primary fails and the backup serves.
            var first = await new ResolvedHistoricalSourceReader(providers).ReadAsync(requirement);
            first.Decision.EligibleInOrder.Should().Equal("acme-primary", "acme-backup");
            first.Attempts.Select(a => (a.SourceId, a.Outcome)).Should().Equal(("acme-primary", "failed"), ("acme-backup", "served"));

            // Run 2: the retained failure receipt orders the backup first; the primary is not asked.
            _clock.Advance(TimeSpan.FromMinutes(1));
            var requestsBefore = handler.Requests.Count(r => r.Uri.Host == "primary.acme.example");
            var second = await new ResolvedHistoricalSourceReader(providers).ReadAsync(requirement);
            second.ServedBy.Should().Be("acme-backup");
            second.Decision.EligibleInOrder.Should().Equal("acme-backup", "acme-primary");
            second.Decision.Evaluations.Single(e => e.SourceId == "acme-primary").Findings.Should().Contain(f => f.Code == "source-failing" && !f.Blocking);
            handler.Requests.Count(r => r.Uri.Host == "primary.acme.example").Should().Be(requestsBefore);

            // Without health observation, priority order is unchanged.
            new ResolvedHistoricalSourceReader(providers, observeHealth: false).Resolve(requirement)
                .EligibleInOrder.Should().Equal("acme-primary", "acme-backup");

            // The failing primary remains a last resort, and a later success is how it recovers.
            primaryDown = false;
            _clock.Advance(TimeSpan.FromMinutes(1));
            var pinned = await new ResolvedHistoricalSourceReader(providers).ReadAsync(requirement with { PinnedSources = ["acme-primary"] });
            pinned.ServedBy.Should().Be("acme-primary");
            var recovered = await new ResolvedHistoricalSourceReader(providers).ResolveAsync(requirement);
            recovered.EligibleInOrder.Should().Equal("acme-primary", "acme-backup");

            // A new failure after a success degrades the primary; the operator preview explains the
            // same ordering from the same receipts.
            primaryDown = true;
            _clock.Advance(TimeSpan.FromMinutes(1));
            await new ResolvedHistoricalSourceReader(providers).ReadAsync(requirement with { PinnedSources = ["acme-primary", "acme-backup"] });
            var catalog = new DeclarativeConnectorCatalogService(runtime, store, definitions);
            var preview = await catalog.ResolveAsync(requirement, configured, _clock.GetUtcNow());
            preview.Scope.Should().Be("declarative-instances+health");
            preview.Decision.EligibleInOrder.Should().Equal("acme-backup", "acme-primary");
            preview.Decision.Evaluations.Single(e => e.SourceId == "acme-primary").Findings.Should().Contain(f => f.Code == "source-degraded");
        }
        finally
        {
            foreach (var provider in providers)
                provider.Dispose();
        }
    }

    [Fact]
    public async Task CatalogWithoutEvidence_ResolvesByPriorityAlone()
    {
        var catalog = new DeclarativeConnectorCatalogService(Runtime(StubHandler.Json(GoodPage), ("acme-api-key", "k")), null,
            Definitions(("acme.json", AcmeDefinition)));

        var preview = await catalog.ResolveAsync(new HistoricalSourceRequirement("AAPL", From, To, HistoricalPriceBasis.Raw, "USD"),
            [Instance("acme-b", "acme-api-key", priority: 20), Instance("acme-a", "acme-api-key", priority: 10)], _clock.GetUtcNow());

        preview.Scope.Should().Be("declarative-instances");
        preview.Decision.EligibleInOrder.Should().Equal("acme-a", "acme-b");
    }

    private static HistoricalSourceFinding Finding(HistoricalSourceDecision decision, string sourceId)
        => decision.Evaluations.Single(e => e.SourceId == sourceId).Findings.Single(f => f.Code.StartsWith("source-", StringComparison.Ordinal));
}
