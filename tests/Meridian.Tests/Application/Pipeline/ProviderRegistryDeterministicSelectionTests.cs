using FluentAssertions;
using Meridian.Infrastructure;
using Meridian.Infrastructure.Adapters.Core;
using NSubstitute;
using Xunit;

namespace Meridian.Tests.Application.Pipeline;

public sealed class ProviderRegistryDeterministicSelectionTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Streaming_registration_apis_share_one_alias_normalized_factory(bool replaceThroughCapabilityApi)
    {
        using var registry = new ProviderRegistry();
        var original = Substitute.For<IMarketDataClient>();
        var replacement = Substitute.For<IMarketDataClient>();

        if (replaceThroughCapabilityApi)
        {
            registry.RegisterStreamingFactory("interactive-brokers", () => original);
            registry.GetCapability<IMarketDataClient>("ibkr").Should().BeSameAs(original);
            registry.RegisterCapabilityFactory(" IB ", typeof(IMarketDataClient), () => replacement);
        }
        else
        {
            registry.RegisterCapabilityFactory(" IB ", typeof(IMarketDataClient), () => original);
            registry.CreateStreamingClient("interactive-brokers").Should().BeSameAs(original);
            registry.RegisterStreamingFactory("ibkr", () => replacement);
        }

        registry.GetCapability<IMarketDataClient>("interactive-brokers").Should().BeSameAs(replacement);
        registry.CreateStreamingClient(" IBKR ").Should().BeSameAs(replacement);
        registry.SupportedStreamingSources.Should().Equal("ibkr");
        registry.Disable("interactive_brokers");
        registry.GetCapability<IMarketDataClient>("ib").Should().BeNull();
        var createDisabled = () => registry.CreateStreamingClient("ibkr");
        createDisabled.Should().Throw<InvalidOperationException>();
        registry.SupportedStreamingSources.Should().BeEmpty(
            "disabled families cannot advertise a currently supported streaming source");

        registry.Enable(" IB ");
        registry.GetCapability<IMarketDataClient>("ibkr").Should().BeSameAs(replacement);
        registry.CreateStreamingClient("interactive-brokers").Should().BeSameAs(replacement);
        registry.SupportedStreamingSources.Should().Equal("ibkr");
    }

    [Fact]
    public async Task GetBestBackfillProviderAsync_WhenEqualPriority_SelectsOrdinallyByProviderId()
    {
        var registry = new ProviderRegistry();
        var zulu = CreateBackfillProvider("zulu", priority: 10, isAvailable: true);
        var alpha = CreateBackfillProvider("alpha", priority: 10, isAvailable: true);

        registry.Register(zulu);
        registry.Register(alpha);

        var best = await registry.GetBestBackfillProviderAsync();

        best.Should().NotBeNull();
        best!.ProviderId.Should().Be("alpha");
    }

    [Fact]
    public async Task GetBestBackfillProviderAsync_SkipsDegradedProvider_ThenUsesDeterministicTieBreak()
    {
        var registry = new ProviderRegistry();
        var degraded = CreateBackfillProvider("alpha", priority: 5, isAvailable: false);
        var zulu = CreateBackfillProvider("zulu", priority: 10, isAvailable: true);
        var beta = CreateBackfillProvider("beta", priority: 10, isAvailable: true);

        registry.Register(zulu);
        registry.Register(beta);
        registry.Register(degraded);

        var best = await registry.GetBestBackfillProviderAsync();

        best.Should().NotBeNull();
        best!.ProviderId.Should().Be("beta");
    }

    private static IHistoricalDataProvider CreateBackfillProvider(string id, int priority, bool isAvailable)
    {
        var mock = Substitute.For<IHistoricalDataProvider>();
        mock.ProviderId.Returns(id);
        mock.ProviderDisplayName.Returns($"{id} provider");
        mock.ProviderDescription.Returns("test");
        mock.ProviderPriority.Returns(priority);
        mock.ProviderCapabilities.Returns(ProviderCapabilities.BackfillBarsOnly);
        mock.Name.Returns(id);
        mock.Description.Returns("test");
        mock.Capabilities.Returns(new HistoricalDataCapabilities());
        mock.IsAvailableAsync(Arg.Any<CancellationToken>()).Returns(isAvailable);
        return mock;
    }
}
