using System.Collections.Concurrent;
using FluentAssertions;
using Meridian.Application.Pipeline;
using Meridian.Application.UI;
using Meridian.Contracts.Domain.Models;
using Meridian.Core.Config;
using Meridian.Infrastructure.Adapters.Core;
using Meridian.Storage.Sinks;
using Meridian.Tests.Infrastructure;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;
using Coordinator = Meridian.Application.Backfill.BackfillCoordinator;
using Request = Meridian.Application.Backfill.BackfillRequest;

namespace Meridian.Tests.Application.Backfill;

/// <summary>
/// Each backfill run builds its own <see cref="EventPipeline"/> and <see cref="JsonlStorageSink"/>.
/// Both used to be constructed without a logger, so a run's flush failures, sink write errors and
/// consumer faults fell back to <c>NullLogger</c> and never reached the host log (performance-001).
/// </summary>
/// <remarks>
/// A run increments the process-wide backfill-run counters, so this class shares the collection
/// that serializes exact assertions on them.
/// </remarks>
[Collection("PrometheusResettableTotals")]
public sealed class BackfillPipelineLoggingTests : TempDirectoryTestBase
{
    private static readonly DateOnly Session = new(2024, 1, 3);

    [Fact]
    public async Task RunAsync_GivesTheRunPipelineAndSinkLoggersFromTheHostFactory()
    {
        var config = new ConfigStore(Path.Combine(TestDataRoot, "appsettings.json"));
        await config.SaveAsync(new AppConfig(DataRoot: TestDataRoot,
            Backfill: new BackfillConfig(EnableSymbolResolution: false)));
        var registry = new ProviderRegistry();
        registry.Register(new SingleBarProvider());
        var loggerFactory = new RecordingLoggerFactory();
        using var coordinator = new Coordinator(config, registry, loggerFactory: loggerFactory);

        var result = await coordinator.RunAsync(new Request("single", ["SPY"], Session, Session));

        result.Success.Should().BeTrue();
        loggerFactory.Categories.Should().Contain(typeof(EventPipeline).FullName!,
            "the run pipeline's flush, backpressure and consumer-fault logs must reach the host log");
        loggerFactory.Categories.Should().Contain(typeof(JsonlStorageSink).FullName!,
            "the run sink's write and flush failures must reach the host log");
    }

    [Fact]
    public async Task RunAsync_WithoutAHostFactory_StillCompletes()
    {
        // The fallback is a Serilog-backed factory over the coordinator's own logger.
        var config = new ConfigStore(Path.Combine(TestDataRoot, "appsettings.json"));
        await config.SaveAsync(new AppConfig(DataRoot: TestDataRoot,
            Backfill: new BackfillConfig(EnableSymbolResolution: false)));
        var registry = new ProviderRegistry();
        registry.Register(new SingleBarProvider());
        using var coordinator = new Coordinator(config, registry);

        var result = await coordinator.RunAsync(new Request("single", ["SPY"], Session, Session));

        result.Success.Should().BeTrue();
        result.BarsWritten.Should().Be(1);
    }

    private sealed class RecordingLoggerFactory : ILoggerFactory
    {
        private readonly ConcurrentQueue<string> _categories = new();

        public IReadOnlyCollection<string> Categories => _categories.ToArray();

        public ILogger CreateLogger(string categoryName)
        {
            _categories.Enqueue(categoryName);
            return NullLogger.Instance;
        }

        public void AddProvider(ILoggerProvider provider)
        {
        }

        public void Dispose()
        {
        }
    }

    private sealed class SingleBarProvider : IHistoricalDataProvider
    {
        public string Name => "single";
        public string DisplayName => "single";
        public string Description => string.Empty;
        public int Priority => 1;

        public Task<bool> IsAvailableAsync(CancellationToken ct = default) => Task.FromResult(true);

        public Task<IReadOnlyList<HistoricalBar>> GetDailyBarsAsync(string symbol, DateOnly? from, DateOnly? to,
            CancellationToken ct = default)
            => Task.FromResult<IReadOnlyList<HistoricalBar>>([new(symbol, Session, 10, 10, 10, 10, 10, Name)]);
    }
}
