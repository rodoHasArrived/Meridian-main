using FluentAssertions;
using Meridian.Application.Backfill;
using Meridian.Application.UI;
using Meridian.Contracts.Domain.Models;
using Meridian.Core.Config;
using Meridian.Infrastructure.Adapters.Core;
using Xunit;

namespace Meridian.Tests.Application.Backfill;

/// <summary>
/// A provider health check reports what was observed. A check the caller stopped observed
/// nothing, so it must surface cancellation instead of an "unhealthy" row per provider.
/// </summary>
public sealed class BackfillCoordinatorHealthCancellationTests : IDisposable
{
    private readonly string _testRoot = Directory.CreateTempSubdirectory("meridian-backfill-health-").FullName;

    public void Dispose()
    {
        if (Directory.Exists(_testRoot))
            Directory.Delete(_testRoot, recursive: true);
    }

    [Fact]
    public async Task CallerCancellationPropagatesAndStopsProbingRemainingProviders()
    {
        using var cts = new CancellationTokenSource();
        var first = new ProbeProvider("alpha", 1, ct =>
        {
            cts.Cancel();
            ct.ThrowIfCancellationRequested();
            return true;
        });
        var second = new ProbeProvider("beta", 2, _ => true);
        using var coordinator = await CreateCoordinatorAsync(first, second);

        var act = () => coordinator.CheckProviderHealthAsync(cts.Token);

        await act.Should().ThrowAsync<OperationCanceledException>();
        first.Probes.Should().Be(1);
        second.Probes.Should().Be(0, "a cancelled check must not keep probing with a dead token");
    }

    [Fact]
    public async Task ProviderFailureIsStillReportedAsUnhealthyAndLaterProvidersAreProbed()
    {
        var failing = new ProbeProvider("alpha", 1, _ => throw new InvalidOperationException("vendor outage"));
        var healthy = new ProbeProvider("beta", 2, _ => true);
        using var coordinator = await CreateCoordinatorAsync(failing, healthy);

        var health = await coordinator.CheckProviderHealthAsync(CancellationToken.None);

        health["alpha"].IsAvailable.Should().BeFalse();
        health["alpha"].Message.Should().Be("vendor outage");
        health["beta"].IsAvailable.Should().BeTrue();
    }

    [Fact]
    public async Task ProviderOwnTimeoutIsReportedAsUnhealthyRatherThanCallerCancellation()
    {
        // The provider's internal timeout is a provider failure: the caller's token is not cancelled.
        var timingOut = new ProbeProvider("alpha", 1, _ => throw new OperationCanceledException("probe timed out"));
        var healthy = new ProbeProvider("beta", 2, _ => true);
        using var coordinator = await CreateCoordinatorAsync(timingOut, healthy);

        var health = await coordinator.CheckProviderHealthAsync(CancellationToken.None);

        health["alpha"].IsAvailable.Should().BeFalse();
        health["beta"].IsAvailable.Should().BeTrue();
    }

    private async Task<BackfillCoordinator> CreateCoordinatorAsync(params IHistoricalDataProvider[] providers)
    {
        var store = new ConfigStore(Path.Combine(_testRoot, "appsettings.json"));
        await store.SaveAsync(new AppConfig(DataRoot: Path.Combine(_testRoot, "data")));

        var registry = new ProviderRegistry();
        foreach (var provider in providers)
            registry.Register(provider);

        return new BackfillCoordinator(store, registry);
    }

    private sealed class ProbeProvider(string name, int priority, Func<CancellationToken, bool> probe) : IHistoricalDataProvider
    {
        public int Priority { get; } = priority;
        public int Probes { get; private set; }
        public string Name { get; } = name;
        public string DisplayName { get; } = name;
        public string Description => string.Empty;

        public Task<bool> IsAvailableAsync(CancellationToken ct = default)
        {
            Probes++;
            try
            {
                return Task.FromResult(probe(ct));
            }
            catch (Exception ex)
            {
                return Task.FromException<bool>(ex);
            }
        }

        public Task<IReadOnlyList<HistoricalBar>> GetDailyBarsAsync(
            string symbol, DateOnly? from, DateOnly? to, CancellationToken ct = default)
            => Task.FromResult<IReadOnlyList<HistoricalBar>>([]);
    }
}
