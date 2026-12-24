using FluentAssertions;
using Meridian.Application.Backfill;
using Meridian.Application.UI;
using Meridian.Core.Config;
using Meridian.Infrastructure.Adapters.Core;
using Meridian.Infrastructure.Adapters.YahooFinance;
using Xunit;
using BackfillRequest = Meridian.Application.Backfill.BackfillRequest;

namespace Meridian.Tests.Application.Backfill;

public sealed class BackfillCoordinatorPreviewTests : IDisposable
{
    private readonly string _testRoot;
    private readonly string _configPath;
    private readonly string _dataRoot;

    public BackfillCoordinatorPreviewTests()
    {
        _testRoot = Path.Combine(Path.GetTempPath(), $"mdc_backfill_preview_{Guid.NewGuid():N}");
        _configPath = Path.Combine(_testRoot, "appsettings.json");
        _dataRoot = Path.Combine(_testRoot, "data");
        Directory.CreateDirectory(_testRoot);
    }

    public void Dispose()
    {
        if (Directory.Exists(_testRoot))
            Directory.Delete(_testRoot, recursive: true);
    }

    [Fact]
    public async Task PreviewAsync_IntradayRequest_IgnoresDailyFilesWhenCheckingExistingData()
    {
        await using var fixture = await CreateCoordinatorAsync();
        var symbolDir = Path.Combine(_dataRoot, "historical", "SPY");
        Directory.CreateDirectory(symbolDir);
        await File.WriteAllTextAsync(Path.Combine(symbolDir, "bar_daily_2024-01-02.jsonl"), "{}");

        var preview = await fixture.Coordinator.PreviewAsync(new BackfillRequest(
            "yahoo",
            ["SPY"],
            new DateOnly(2024, 1, 1),
            new DateOnly(2024, 1, 2),
            DataGranularity.Minute1));

        var symbol = preview.Symbols.Should().ContainSingle().Subject;
        symbol.ExistingData.HasData.Should().BeFalse();
        symbol.ExistingData.FileCount.Should().Be(0);
        symbol.WouldOverwrite.Should().BeFalse();
    }

    [Theory]
    [InlineData("bar_1min")]
    [InlineData("bar_weekly")]
    [InlineData("bar_monthly")]
    public async Task PreviewAsync_DailyRequest_IgnoresNonDailyFilesWhenCheckingExistingData(string prefix)
    {
        await using var fixture = await CreateCoordinatorAsync();
        var symbolDir = Path.Combine(_dataRoot, "historical", "SPY");
        Directory.CreateDirectory(symbolDir);
        await File.WriteAllTextAsync(Path.Combine(symbolDir, $"{prefix}_2024-01-02.jsonl"), "{}");

        var preview = await fixture.Coordinator.PreviewAsync(new BackfillRequest(
            "yahoo",
            ["SPY"],
            new DateOnly(2024, 1, 1),
            new DateOnly(2024, 1, 2),
            DataGranularity.Daily));

        var symbol = preview.Symbols.Should().ContainSingle().Subject;
        symbol.ExistingData.HasData.Should().BeFalse();
        symbol.ExistingData.FileCount.Should().Be(0);
        symbol.WouldOverwrite.Should().BeFalse();
    }

    [Fact]
    public async Task PreviewAsync_DailyRequest_DetectsCurrentStorageLayout()
    {
        await using var fixture = await CreateCoordinatorAsync();
        var symbolDir = Path.Combine(_dataRoot, "INDI", "HistoricalBar");
        Directory.CreateDirectory(symbolDir);
        await File.WriteAllTextAsync(Path.Combine(symbolDir, "2026-04-20.jsonl.gz"), "{}");
        await File.WriteAllTextAsync(Path.Combine(symbolDir, "2026-05-15.jsonl.gz"), "{}");

        var preview = await fixture.Coordinator.PreviewAsync(new BackfillRequest(
            "yahoo",
            ["INDI"],
            new DateOnly(2026, 4, 18),
            new DateOnly(2026, 5, 15),
            DataGranularity.Daily));

        var symbol = preview.Symbols.Should().ContainSingle().Subject;
        symbol.ExistingData.HasData.Should().BeTrue();
        symbol.ExistingData.FileCount.Should().Be(2);
        symbol.ExistingData.ExistingFrom.Should().Be(new DateOnly(2026, 4, 20));
        symbol.ExistingData.ExistingTo.Should().Be(new DateOnly(2026, 5, 15));
        symbol.ExistingData.IsComplete.Should().BeTrue();
        symbol.WouldOverwrite.Should().BeFalse();
    }

    [Theory]
    [InlineData("yahoo", true, true)]
    [InlineData("composite", false, true)]
    [InlineData("yahoo", false, false)]
    public async Task RequestProviders_ExposeOnlyTheCompositeRouteConstructedByTheHost(
        string configured, bool fallback, bool expectComposite)
    {
        await using var fixture = await CreateCoordinatorAsync(new BackfillConfig(Provider: configured, EnableFallback: fallback));
        var coordinator = fixture.Coordinator;
        static string Name(object item) => System.Text.Json.JsonSerializer.SerializeToElement(item).GetProperty("Name").GetString()!;
        coordinator.DescribeProviders(null).Select(Name).Should().Equal("yahoo");
        var routes = coordinator.DescribeRequestProviders(null).Select(Name).ToArray();
        routes.Should().Contain("yahoo");
        routes.Count(name => name == "composite").Should().Be(expectComposite ? 1 : 0);
        var request = new BackfillRequest("composite", ["SPY"], new DateOnly(2024, 1, 1), new DateOnly(2024, 1, 2));
        if (expectComposite)
            coordinator.ValidateRequest(request);
        else
        {
            var validate = () => coordinator.ValidateRequest(request);
            validate.Should().Throw<InvalidOperationException>().WithMessage("*Unknown backfill provider*");
        }
    }

    private async Task<PreviewFixture> CreateCoordinatorAsync(BackfillConfig? backfill = null)
    {
        var store = new ConfigStore(_configPath);
        await store.SaveAsync(new AppConfig(DataRoot: _dataRoot, Backfill: backfill));

        var registry = new ProviderRegistry();
        registry.Register(new YahooFinanceHistoricalDataProvider());

        return new PreviewFixture(new BackfillCoordinator(store, registry));
    }

    private sealed class PreviewFixture : IAsyncDisposable
    {
        public PreviewFixture(BackfillCoordinator coordinator)
        {
            Coordinator = coordinator;
        }

        public BackfillCoordinator Coordinator { get; }

        public ValueTask DisposeAsync()
        {
            Coordinator.Dispose();
            return ValueTask.CompletedTask;
        }
    }
}
