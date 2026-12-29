using FluentAssertions;
using Meridian.Application.Subscriptions.Services;
using Meridian.Contracts.Domain;
using Meridian.Core.Subscriptions.Models;
using Meridian.Infrastructure.Adapters.Core;
using NSubstitute;

namespace Meridian.Tests.SymbolSearch;

public sealed class SymbolSearchCancellationTests
{
    [Fact]
    public async Task Search_CancellationDuringProviderSearchPropagates()
    {
        using var cts = new CancellationTokenSource();
        var provider = Provider();
        provider.SearchAsync(Arg.Any<string>(), Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns(callInfo =>
            {
                var ct = callInfo.ArgAt<CancellationToken>(2);
                cts.Cancel();
                return Task.FromCanceled<IReadOnlyList<SymbolSearchResult>>(ct);
            });
        using var service = Service(provider);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => service.SearchAsync(new("AAPL"), cts.Token));
    }

    [Fact]
    public async Task Search_ProviderIgnoresCancellation_DoesNotPublishCancelledResponseToCache()
    {
        using var cts = new CancellationTokenSource();
        var provider = Provider();
        var calls = 0;
        provider.SearchAsync(Arg.Any<string>(), Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                if (++calls == 1)
                    cts.Cancel();
                return Task.FromResult<IReadOnlyList<SymbolSearchResult>>([]);
            });
        using var service = Service(provider);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => service.SearchAsync(new("AAPL"), cts.Token));
        await service.SearchAsync(new("AAPL"));

        calls.Should().Be(2);
    }

    [Fact]
    public async Task Search_CancelledRequestDoesNotReturnCachedResponse()
    {
        var provider = Provider();
        provider.SearchAsync(Arg.Any<string>(), Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns([]);
        using var service = Service(provider);
        await service.SearchAsync(new("AAPL"));
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => service.SearchAsync(new("AAPL"), cts.Token));
    }

    [Fact]
    public async Task Details_CancellationDoesNotFallThroughToAnotherProvider()
    {
        using var cts = new CancellationTokenSource();
        var provider = Provider();
        provider.GetDetailsAsync(Arg.Any<SymbolId>(), Arg.Any<CancellationToken>())
            .Returns(callInfo =>
            {
                var ct = callInfo.ArgAt<CancellationToken>(1);
                cts.Cancel();
                return Task.FromCanceled<SymbolDetails?>(ct);
            });
        using var service = Service(provider);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => service.GetDetailsAsync("AAPL", ct: cts.Token));
    }

    [Fact]
    public async Task ProviderAvailability_CancellationPropagates()
    {
        using var cts = new CancellationTokenSource();
        var provider = Provider();
        provider.IsAvailableAsync(Arg.Any<CancellationToken>()).Returns(callInfo =>
        {
            var ct = callInfo.ArgAt<CancellationToken>(0);
            cts.Cancel();
            return Task.FromCanceled<bool>(ct);
        });
        using var service = Service(provider);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => service.GetProvidersAsync(cts.Token));
    }

    private static ISymbolSearchProvider Provider()
    {
        var provider = Substitute.For<ISymbolSearchProvider>();
        provider.Name.Returns("test");
        provider.Priority.Returns(1);
        provider.IsAvailableAsync(Arg.Any<CancellationToken>()).Returns(true);
        return provider;
    }

    private static SymbolSearchService Service(ISymbolSearchProvider provider)
        => new([provider], null, new MetadataEnrichmentService());
}
