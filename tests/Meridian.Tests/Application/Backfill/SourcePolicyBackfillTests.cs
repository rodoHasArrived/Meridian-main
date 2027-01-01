using System.Text.Json;
using FluentAssertions;
using Meridian.Application.Backfill;
using Meridian.Application.Pipeline;
using Meridian.Application.Scheduling;
using Meridian.Contracts.Domain.Models;
using Meridian.Core.Config;
using Meridian.Infrastructure.Adapters.Core;
using Meridian.ProviderSdk;
using Meridian.Tests.Integration;
using Xunit;
using static Meridian.Tests.Infrastructure.Providers.Declarative.DeclarativeConnectorFixtures;
using Meridian.Tests.Infrastructure.Providers.Declarative;
using AppBackfillRequest = Meridian.Application.Backfill.BackfillRequest;

namespace Meridian.Tests.Application.Backfill;

/// <summary>
/// Backfill under a <see cref="HistoricalSourcePolicy"/>: manual and scheduled backfills only use
/// sources that satisfy the required price basis, currency and use, compiled providers are judged
/// by their declared daily basis and the operator's licence declarations, and a request no eligible
/// source can serve fails instead of being filled from an incompatible source.
/// </summary>
public sealed class SourcePolicyBackfillTests : IAsyncLifetime
{
    private static readonly DateOnly From = new(2024, 1, 3);
    private static readonly DateOnly To = new(2024, 1, 4);
    private InMemoryStorageSink _sink = null!;
    private EventPipeline _pipeline = null!;

    public Task InitializeAsync()
    {
        _sink = new InMemoryStorageSink();
        _pipeline = new EventPipeline(_sink, capacity: 10_000, enablePeriodicFlush: false);
        return Task.CompletedTask;
    }

    public async Task DisposeAsync() => await _pipeline.DisposeAsync();

    private static HistoricalSourcePolicy Raw(string? use = null, string? currency = null)
        => new() { PriceBasis = "raw", Use = use, Currency = currency };

    [Fact]
    public async Task ReviewedInstance_StoresOnlyApprovedBars_AndUsesDistinctCoverage()
    {
        var handler = StubHandler.Json(GoodPage);
        using var runtime = Runtime(handler, ("acme-api-key", "fixture"));
        var definition = Definitions(("acme.json", AcmeDefinition));
        var instance = Instance("acme-us");
        var reviewed = runtime.Discover([instance], definition).Instances.Single();
        var changed = runtime.Discover([instance with { Priority = 8 }], definition).Instances.Single();
        using var adapter = runtime.Activate(reviewed, out _)!;
        using var service = new HistoricalBackfillService([adapter]);
        var request = new AppBackfillRequest("acme-us", ["AAPL"], new DateOnly(2026, 1, 5), new DateOnly(2026, 1, 6))
        {
            SourcePolicy = Raw() with { PinnedSources = [$"acme-us@{reviewed.Provenance.InstanceRevision}"] }
        };
        var mismatch = request with
        {
            SourcePolicy = Raw() with { PinnedSources = [$"acme-us@{changed.Provenance.InstanceRevision}"] }
        };
        service.ResolveCheckpointFeed(request).Should().NotBe(service.ResolveCheckpointFeed(mismatch));
        var refused = await service.RunAsync(mismatch, _pipeline);
        refused.Success.Should().BeFalse();
        handler.Requests.Should().BeEmpty();
        var accepted = await service.RunAsync(request, _pipeline);
        await _pipeline.FlushAsync();
        accepted.Success.Should().BeTrue(accepted.Error);
        handler.Requests.Should().ContainSingle();
        _sink.StoredEvents.Should().HaveCount(2).And.OnlyContain(e => e.Source == "acme-us");
    }

    [Fact]
    public async Task CompositeBackfill_WithRawPolicy_SkipsAHigherPriorityAdjustedSource_AndStoresOnlyRawBars()
    {
        var adjusted = new DeclaredProvider("adjusted-vendor", 1, HistoricalPriceBasis.FullyAdjusted);
        var raw = new DeclaredProvider("raw-vendor", 2, HistoricalPriceBasis.Raw);
        using var composite = new CompositeHistoricalDataProvider([adjusted, raw], ownsProviders: false);
        using var service = new HistoricalBackfillService([composite, adjusted, raw]);

        var result = await service.RunAsync(
            new AppBackfillRequest("composite", ["SPY"], From, To) { SourcePolicy = Raw() }, _pipeline);
        await _pipeline.FlushAsync();

        result.Success.Should().BeTrue(result.Error);
        adjusted.Calls.Should().Be(0, "a source excluded by the required basis is never asked");
        raw.Calls.Should().Be(1);
        _sink.StoredEvents.Should().NotBeEmpty().And.OnlyContain(e => e.Source == "raw-vendor");
    }

    [Fact]
    public async Task CompositeBackfill_WithoutPolicy_KeepsPriorityRouting()
    {
        var adjusted = new DeclaredProvider("adjusted-vendor", 1, HistoricalPriceBasis.FullyAdjusted);
        var raw = new DeclaredProvider("raw-vendor", 2, HistoricalPriceBasis.Raw);
        using var composite = new CompositeHistoricalDataProvider([adjusted, raw], ownsProviders: false);
        using var service = new HistoricalBackfillService([composite, adjusted, raw]);

        var result = await service.RunAsync(new AppBackfillRequest("composite", ["SPY"], From, To), _pipeline);
        await _pipeline.FlushAsync();

        result.Success.Should().BeTrue(result.Error);
        _sink.StoredEvents.Should().OnlyContain(e => e.Source == "adjusted-vendor", "behavior without a policy is unchanged");
    }

    [Fact]
    public async Task NoEligibleSource_FailsTheSymbol_InsteadOfUsingAnIncompatibleSource()
    {
        var adjusted = new DeclaredProvider("adjusted-vendor", 1, HistoricalPriceBasis.FullyAdjusted);
        var undeclared = new DeclaredProvider("undeclared-vendor", 2, HistoricalPriceBasis.Unknown);
        using var composite = new CompositeHistoricalDataProvider([adjusted, undeclared], ownsProviders: false);
        using var service = new HistoricalBackfillService([composite, adjusted, undeclared]);

        var result = await service.RunAsync(
            new AppBackfillRequest("composite", ["SPY"], From, To) { SourcePolicy = Raw() }, _pipeline);
        await _pipeline.FlushAsync();

        result.Success.Should().BeFalse();
        adjusted.Calls.Should().Be(0);
        undeclared.Calls.Should().Be(0);
        _sink.StoredEvents.Should().BeEmpty();
    }

    [Fact]
    public async Task NamedProvider_IsConfirmedOrRefusedByThePolicy()
    {
        var adjusted = new DeclaredProvider("adjusted-vendor", 1, HistoricalPriceBasis.FullyAdjusted);
        using var service = new HistoricalBackfillService([adjusted]);

        var refused = await service.RunAsync(
            new AppBackfillRequest("adjusted-vendor", ["SPY"], From, To) { SourcePolicy = Raw() }, _pipeline);
        var accepted = await service.RunAsync(
            new AppBackfillRequest("adjusted-vendor", ["SPY"], From, To) { SourcePolicy = new() { PriceBasis = "fullyAdjusted" } }, _pipeline);

        refused.Success.Should().BeFalse();
        accepted.Success.Should().BeTrue(accepted.Error);
        adjusted.Calls.Should().Be(1);
    }

    [Fact]
    public async Task RedistributionUse_RequiresTheOperatorsDeclaration_ForCompiledProviders()
    {
        var licensed = new DeclaredProvider("licensed-vendor", 2, HistoricalPriceBasis.Raw);
        var internalOnly = new DeclaredProvider("internal-vendor", 1, HistoricalPriceBasis.Raw);
        using var composite = new CompositeHistoricalDataProvider([licensed, internalOnly], ownsProviders: false);
        using var service = new HistoricalBackfillService([composite, licensed, internalOnly])
        {
            SourceDeclarations =
            [
                new HistoricalSourceDeclarationConfig("licensed-vendor", ["research", "redistribution"], "usd"),
                new HistoricalSourceDeclarationConfig("internal-vendor", ["research", "not-a-use"]),
            ]
        };

        var result = await service.RunAsync(
            new AppBackfillRequest("composite", ["SPY"], From, To) { SourcePolicy = Raw("redistribution", "USD") }, _pipeline);
        await _pipeline.FlushAsync();

        result.Success.Should().BeTrue(result.Error);
        internalOnly.Calls.Should().Be(0);
        _sink.StoredEvents.Should().OnlyContain(e => e.Source == "licensed-vendor");
    }

    [Fact]
    public void Declarations_NeverWidenAccessWithUnreadableValues()
    {
        var candidate = ResolvedHistoricalSourceReader.Describe(new DeclaredProvider("vendor", 1, HistoricalPriceBasis.Raw));

        ResolvedHistoricalSourceReader.ApplyDeclaration(candidate, new("vendor", ["bogus"], "dollars"))
            .Should().Match<HistoricalSourceCandidate>(c => c.PermittedUses!.Count == 0 && c.DeclaredCurrency == null);
        ResolvedHistoricalSourceReader.ApplyDeclaration(candidate, new("vendor"))
            .PermittedUses.Should().BeNull("omitting uses keeps the internal-use default");
    }

    [Theory]
    [InlineData("sideways", null, null)]
    [InlineData(null, "dollars", null)]
    [InlineData(null, null, "trading")]
    public void InvalidPolicy_IsRejectedBeforeAnyRequest(string? basis, string? currency, string? use)
    {
        using var service = new HistoricalBackfillService([new DeclaredProvider("raw-vendor", 1, HistoricalPriceBasis.Raw)]);

        var act = () => service.ValidateRequest(new AppBackfillRequest("raw-vendor", ["SPY"], From, To)
        {
            SourcePolicy = new() { PriceBasis = basis, Currency = currency, Use = use }
        });

        act.Should().Throw<InvalidOperationException>().WithMessage("Invalid source policy*");
    }

    [Fact]
    public void Policy_AppliesToDailyBarsOnly()
    {
        using var service = new HistoricalBackfillService([new DeclaredProvider("raw-vendor", 1, HistoricalPriceBasis.Raw)]);

        var act = () => service.ValidateRequest(new AppBackfillRequest("raw-vendor", ["SPY"], From, To, DataGranularity.Hour1)
        {
            SourcePolicy = Raw()
        });

        act.Should().Throw<InvalidOperationException>().WithMessage("*daily bars only*");
    }

    [Fact]
    public void PolicyCoverage_IsRecordedUnderItsOwnFeed()
    {
        var raw = new DeclaredProvider("raw-vendor", 1, HistoricalPriceBasis.Raw);
        using var service = new HistoricalBackfillService([raw]);

        var gated = service.ResolveRunProvider(new AppBackfillRequest("raw-vendor", ["SPY"], From, To) { SourcePolicy = Raw(currency: "usd") });

        gated.Name.Should().Be("raw-vendor");
        gated.CoverageFeed.Should().Be("policy:basis=raw;currency=USD;use=research")
            .And.NotBe(((IHistoricalDataProvider)raw).CoverageFeed, "coverage written under a policy never satisfies a resume without one, or vice versa");
    }

    [Fact]
    public async Task ScheduledJobGate_UsesTheCompositesSources_AndRefusesMislabelledBars()
    {
        var mislabelled = new DeclaredProvider("mislabelled", 1, HistoricalPriceBasis.Raw, emitted: HistoricalPriceBasis.SplitAdjusted);
        var raw = new DeclaredProvider("raw-vendor", 2, HistoricalPriceBasis.Raw);
        using var composite = new CompositeHistoricalDataProvider([mislabelled, raw], ownsProviders: false);

        var gate = BackfillWorkerService.CreateSourcePolicyGate(Raw(), null, composite, null, null);
        var bars = await gate.GetDailyBarsAsync("SPY", From, To);

        gate.Candidates.Select(c => c.SourceId).Should().BeEquivalentTo(["mislabelled", "raw-vendor"]);
        bars.Should().OnlyContain(b => b.Source == "raw-vendor" && b.PriceBasis == HistoricalPriceBasis.Raw);
        mislabelled.Calls.Should().Be(1, "a declared basis is an expectation; returned bars are still checked");
    }

    [Fact]
    public async Task ScheduledJobGate_WithNoEligibleSource_ThrowsAnExplainedUnavailableOutcome()
    {
        using var composite = new CompositeHistoricalDataProvider(
            [new DeclaredProvider("adjusted-vendor", 1, HistoricalPriceBasis.FullyAdjusted)], ownsProviders: false);

        var gate = BackfillWorkerService.CreateSourcePolicyGate(Raw(), null, composite, null, null);
        var act = () => gate.GetDailyBarsAsync("SPY", From, To);

        (await act.Should().ThrowAsync<HistoricalSourceUnavailableException>())
            .WithMessage("*adjusted-vendor: price-basis-mismatch*");
    }

    [Fact]
    public void SchedulePolicy_IsCopiedToEveryJob_AndSurvivesJobAndSchedulePersistence()
    {
        var schedule = new BackfillSchedule { Name = "raw nightly", Symbols = ["SPY"], SourcePolicy = Raw("backtest", "USD") };

        var job = schedule.CreateJob(From, To);
        var restoredJob = JsonSerializer.Deserialize<BackfillJob>(JsonSerializer.Serialize(job))!;
        var restoredSchedule = JsonSerializer.Deserialize<BackfillSchedule>(JsonSerializer.Serialize(schedule))!;

        job.Options.SourcePolicy.Should().Be(schedule.SourcePolicy);
        restoredJob.Options.SourcePolicy!.Describe().Should().Be("basis=raw;currency=USD;use=backtest");
        restoredSchedule.SourcePolicy!.Describe().Should().Be("basis=raw;currency=USD;use=backtest");
    }

    private sealed class DeclaredProvider(string name, int priority, HistoricalPriceBasis declared, HistoricalPriceBasis? emitted = null)
        : IHistoricalDataProvider
    {
        private int _calls;

        public string Name => name;
        public string DisplayName => name;
        public string Description => "synthetic";
        public int Priority => priority;
        public HistoricalPriceBasis DeclaredDailyPriceBasis => declared;
        public int Calls => Volatile.Read(ref _calls);

        public Task<IReadOnlyList<HistoricalBar>> GetDailyBarsAsync(string symbol, DateOnly? from, DateOnly? to, CancellationToken ct = default)
        {
            Interlocked.Increment(ref _calls);
            var basis = emitted ?? declared;
            IReadOnlyList<HistoricalBar> bars =
            [
                new(symbol, From, 100m, 101m, 99m, 100.5m, 1_000, Source: name, PriceBasis: basis),
                new(symbol, To, 100.5m, 102m, 100m, 101.5m, 1_100, Source: name, PriceBasis: basis),
            ];
            return Task.FromResult(bars);
        }
    }
}
