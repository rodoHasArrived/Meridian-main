using FluentAssertions;
using Meridian.Core.Subscriptions.Models;
using Meridian.Application.Subscriptions.Services;
using Meridian.Contracts.Domain;
using Meridian.Infrastructure.Adapters.Core;
using NSubstitute;
using NSubstitute.ExceptionExtensions;
using Xunit;

namespace Meridian.Tests.SymbolSearch;

/// <summary>
/// Unit tests for the SymbolSearchService class.
/// Tests symbol search, details lookup, FIGI integration, and provider payload drift handling.
/// </summary>
public class SymbolSearchServiceTests : IDisposable
{
    private SymbolSearchService? _service;

    public void Dispose()
    {
        _service?.Dispose();
    }

    #region Search Tests

    [Fact]
    public async Task SearchAsync_WithEmptyQuery_ReturnsEmptyResults()
    {
        // Arrange
        var mockProvider = Substitute.For<ISymbolSearchProvider>();
        _service = new SymbolSearchService(
            new[] { mockProvider },
            null,
            new MetadataEnrichmentService());

        var request = new SymbolSearchRequest(Query: "");

        // Act
        var result = await _service.SearchAsync(request);

        // Assert
        result.Results.Should().BeEmpty();
        result.TotalCount.Should().Be(0);
        result.Query.Should().BeEmpty();
    }

    [Fact]
    public async Task SearchAsync_WithValidQuery_ReturnsResults()
    {
        // Arrange
        var mockProvider = Substitute.For<ISymbolSearchProvider>();
        mockProvider.Name.Returns("test");
        mockProvider.DisplayName.Returns("Test Provider");
        mockProvider.Priority.Returns(1);
        mockProvider.IsAvailableAsync(Arg.Any<CancellationToken>())
            .Returns(true);
        mockProvider.SearchAsync("AAPL", Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns(new List<SymbolSearchResult>
            {
                new("AAPL", "Apple Inc.", "NASDAQ", "Stock", "US", "USD", "test", 100)
            });

        _service = new SymbolSearchService(
            new[] { mockProvider },
            null,
            new MetadataEnrichmentService());

        var request = new SymbolSearchRequest(Query: "AAPL", Limit: 10);

        // Act
        var result = await _service.SearchAsync(request);

        // Assert
        result.Results.Should().HaveCount(1);
        result.Results[0].Symbol.Should().Be("AAPL");
        result.Results[0].Name.Should().Be("Apple Inc.");
        result.Sources.Should().Contain("test");
    }

    [Fact]
    public async Task SearchAsync_DeduplicatesResultsFromMultipleProviders()
    {
        // Arrange
        var mockProvider1 = Substitute.For<ISymbolSearchProvider>();
        mockProvider1.Name.Returns("provider1");
        mockProvider1.Priority.Returns(1);
        mockProvider1.IsAvailableAsync(Arg.Any<CancellationToken>()).Returns(true);
        mockProvider1.SearchAsync("AAPL", Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns(new List<SymbolSearchResult>
            {
                new("AAPL", "Apple Inc.", "NASDAQ", "Stock", "US", "USD", "provider1", 100)
            });

        var mockProvider2 = Substitute.For<ISymbolSearchProvider>();
        mockProvider2.Name.Returns("provider2");
        mockProvider2.Priority.Returns(2);
        mockProvider2.IsAvailableAsync(Arg.Any<CancellationToken>()).Returns(true);
        mockProvider2.SearchAsync("AAPL", Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns(new List<SymbolSearchResult>
            {
                new("AAPL", "Apple", "NASDAQ", "Stock", "US", "USD", "provider2", 80)
            });

        _service = new SymbolSearchService(
            new[] { mockProvider1, mockProvider2 },
            null,
            new MetadataEnrichmentService());

        var request = new SymbolSearchRequest(Query: "AAPL", Limit: 10);

        // Act
        var result = await _service.SearchAsync(request);

        // Assert
        result.Results.Should().HaveCount(1); // Deduplicated
        result.Results[0].MatchScore.Should().Be(100); // Higher score kept
    }

    [Fact]
    public async Task SearchAsync_DeduplicatesCaseAndWhitespaceVariants_ForStableProviderParity()
    {
        var providerA = Substitute.For<ISymbolSearchProvider>();
        providerA.Name.Returns("openfigi");
        providerA.Priority.Returns(1);
        providerA.IsAvailableAsync(Arg.Any<CancellationToken>()).Returns(true);
        providerA.SearchAsync("MSFT", Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns([
                new SymbolSearchResult("MSFT", "Microsoft Corp", "NASDAQ", "Equity", "US", "USD", "openfigi", 95)
            ]);

        var providerB = Substitute.For<ISymbolSearchProvider>();
        providerB.Name.Returns("finnhub");
        providerB.Priority.Returns(2);
        providerB.IsAvailableAsync(Arg.Any<CancellationToken>()).Returns(true);
        providerB.SearchAsync("MSFT", Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns([
                new SymbolSearchResult(" msft ", "Microsoft Corporation", "NASDAQ", "Stock", "US", "USD", "finnhub", 90)
            ]);

        _service = new SymbolSearchService(
            [providerA, providerB],
            null,
            new MetadataEnrichmentService());

        var result = await _service.SearchAsync(new SymbolSearchRequest(Query: "MSFT", Limit: 10));

        result.Results.Should().HaveCount(1, "symbol casing/spacing variants should collapse to one deterministic result");
        result.Results[0].Symbol.Should().Be("MSFT");
        result.Results[0].Source.Should().Be("openfigi", "highest-score canonical row should win deterministic merge");
    }

    [Fact]
    public async Task SearchAsync_NormalizesWinningLowercaseResultSymbol()
    {
        var provider = Substitute.For<ISymbolSearchProvider>();
        provider.Name.Returns("finnhub");
        provider.Priority.Returns(1);
        provider.IsAvailableAsync(Arg.Any<CancellationToken>()).Returns(true);
        provider.SearchAsync("MSFT", Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns([
                new SymbolSearchResult(" msft ", "Microsoft Corporation", "NASDAQ", "Stock", "US", "USD", "finnhub", 100)
            ]);

        _service = new SymbolSearchService(
            [provider],
            null,
            new MetadataEnrichmentService());

        var result = await _service.SearchAsync(new SymbolSearchRequest(Query: "MSFT", Limit: 10));

        result.Results.Should().ContainSingle();
        result.Results[0].Symbol.Should().Be("MSFT");
    }

    [Fact]
    public async Task Scenario_ProviderSymbolSearchPayloadDrift_DropsMalformedRowsAndPreservesValidMatches()
    {
        var driftingProvider = Substitute.For<ISymbolSearchProvider>();
        driftingProvider.Name.Returns("openfigi");
        driftingProvider.Priority.Returns(1);
        driftingProvider.IsAvailableAsync(Arg.Any<CancellationToken>()).Returns(true);
        driftingProvider.SearchAsync("MSFT", Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns([
                new SymbolSearchResult(null!, "Malformed mapping without ticker", "NASDAQ", "Stock", "US", "USD", "openfigi", 99),
                new SymbolSearchResult("   ", "Blank symbol from upstream drift", "NASDAQ", "Stock", "US", "USD", "openfigi", 98)
            ]);

        var stableProvider = Substitute.For<ISymbolSearchProvider>();
        stableProvider.Name.Returns("finnhub");
        stableProvider.Priority.Returns(2);
        stableProvider.IsAvailableAsync(Arg.Any<CancellationToken>()).Returns(true);
        stableProvider.SearchAsync("MSFT", Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns([
                new SymbolSearchResult(" msft ", "Microsoft Corporation", "NASDAQ", "Stock", "US", "USD", "finnhub", 90)
            ]);

        _service = new SymbolSearchService(
            [driftingProvider, stableProvider],
            null,
            new MetadataEnrichmentService());

        var result = await _service.SearchAsync(new SymbolSearchRequest(Query: "MSFT", Limit: 10));

        result.Results.Should().ContainSingle();
        result.Results[0].Symbol.Should().Be("MSFT");
        result.Results[0].Source.Should().Be("finnhub");
        result.Sources.Should().BeEquivalentTo(["finnhub"], "malformed provider rows should not be counted as contributing sources");
    }

    [Fact]
    public async Task SearchAsync_ExactSymbolMatchOutranksHigherScoredFuzzySecondaryResult()
    {
        var secondaryProvider = Substitute.For<ISymbolSearchProvider>();
        secondaryProvider.Name.Returns("tiingo");
        secondaryProvider.Priority.Returns(7);
        secondaryProvider.IsAvailableAsync(Arg.Any<CancellationToken>()).Returns(true);
        secondaryProvider.SearchAsync("MSFT", Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns([
                new SymbolSearchResult("MSFU", "Microsoft Ultra Fund", "NYSE", "ETF", "US", "USD", null, 100),
                new SymbolSearchResult(" msft ", "Microsoft Corporation", "NASDAQ", "Stock", "US", "USD", null, 70)
            ]);

        _service = new SymbolSearchService(
            [secondaryProvider],
            null,
            new MetadataEnrichmentService());

        var result = await _service.SearchAsync(new SymbolSearchRequest(Query: "MSFT", Limit: 10));

        result.Results.Should().HaveCount(2);
        result.Results[0].Symbol.Should().Be("MSFT", "exact ticker matches should be preferred over fuzzy secondary-provider rows");
        result.Results[0].Source.Should().Be("tiingo", "the service should attribute sparse rows to the provider that returned them");
    }

    [Fact]
    public async Task SearchAsync_KeepsListingsOnDifferentVenuesAndMergesVenueAliases()
    {
        var first = Substitute.For<ISymbolSearchProvider>();
        first.Name.Returns("first");
        first.IsAvailableAsync(Arg.Any<CancellationToken>()).Returns(true);
        first.SearchAsync("DUAL", Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns(new List<SymbolSearchResult>
            {
                new("DUAL", "US listing", "NASDAQ", "Common Stock", Currency: "USD", MatchScore: 100),
                new("DUAL", "Canadian listing", "XTSE", "Stock", Currency: "CAD", MatchScore: 80)
            });
        var second = Substitute.For<ISymbolSearchProvider>();
        second.Name.Returns("second");
        second.IsAvailableAsync(Arg.Any<CancellationToken>()).Returns(true);
        second.SearchAsync("DUAL", Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns(new List<SymbolSearchResult> { new("DUAL", "US listing", "XNAS", "Equity", Figi: "LISTING-US") });
        _service = new SymbolSearchService([first, second], null, new MetadataEnrichmentService());

        var response = await _service.SearchAsync(new SymbolSearchRequest("DUAL", IncludeFigi: false));

        response.Results.Select(result => result.Exchange).Should().Equal("NASDAQ", "XTSE");
        response.Results[0].Figi.Should().Be("LISTING-US");
        response.Results[1].Figi.Should().BeNull();
    }

    [Fact]
    public async Task SearchAsync_UsesProviderConsensusAsTieBreakerForSecondaryAmbiguity()
    {
        var firstProvider = Substitute.For<ISymbolSearchProvider>();
        firstProvider.Name.Returns("alpha");
        firstProvider.Priority.Returns(1);
        firstProvider.IsAvailableAsync(Arg.Any<CancellationToken>()).Returns(true);
        firstProvider.SearchAsync("micro", Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns([
                new SymbolSearchResult("MSH", "Micro Strategic Holdings", "NASDAQ", "Stock", "US", "USD", null, 75)
            ]);

        var secondProvider = Substitute.For<ISymbolSearchProvider>();
        secondProvider.Name.Returns("tiingo");
        secondProvider.Priority.Returns(2);
        secondProvider.IsAvailableAsync(Arg.Any<CancellationToken>()).Returns(true);
        secondProvider.SearchAsync("micro", Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns([
                new SymbolSearchResult("MSFT", "Microsoft Corporation", "NASDAQ", "Stock", "US", "USD", null, 75)
            ]);

        var thirdProvider = Substitute.For<ISymbolSearchProvider>();
        thirdProvider.Name.Returns("twelvedata");
        thirdProvider.Priority.Returns(3);
        thirdProvider.IsAvailableAsync(Arg.Any<CancellationToken>()).Returns(true);
        thirdProvider.SearchAsync("micro", Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns([
                new SymbolSearchResult(" msft ", "Microsoft Corp", "NASDAQ", "Equity", "US", "USD", null, 75)
            ]);

        _service = new SymbolSearchService(
            [firstProvider, secondProvider, thirdProvider],
            null,
            new MetadataEnrichmentService());

        var result = await _service.SearchAsync(new SymbolSearchRequest(Query: "micro", Limit: 10));

        result.Results.Should().HaveCount(2);
        result.Results[0].Symbol.Should().Be("MSFT", "equal-score ambiguity should prefer the symbol corroborated by more providers");
        result.Results[0].Source.Should().Be("tiingo", "provider priority should choose the representative source inside a corroborated symbol group");
        result.Sources.Should().BeEquivalentTo(["alpha", "tiingo", "twelvedata"]);
    }

    [Fact]
    public async Task SearchAsync_WithSpecificProvider_QueriesOnlyThatProvider()
    {
        // Arrange
        var mockProvider1 = Substitute.For<ISymbolSearchProvider>();
        mockProvider1.Name.Returns("provider1");
        mockProvider1.Priority.Returns(1);
        mockProvider1.IsAvailableAsync(Arg.Any<CancellationToken>()).Returns(true);
        mockProvider1.SearchAsync(Arg.Any<string>(), Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns(new List<SymbolSearchResult>
            {
                new("AAPL", "Apple", "NASDAQ", "Stock", "US", "USD", "provider1", 100)
            });

        var mockProvider2 = Substitute.For<ISymbolSearchProvider>();
        mockProvider2.Name.Returns("provider2");
        mockProvider2.Priority.Returns(2);

        _service = new SymbolSearchService(
            new[] { mockProvider1, mockProvider2 },
            null,
            new MetadataEnrichmentService());

        var request = new SymbolSearchRequest(Query: "AAPL", Provider: "provider1");

        // Act
        var result = await _service.SearchAsync(request);

        // Assert
        result.Sources.Should().Contain("provider1");
        _ = mockProvider2.DidNotReceive().SearchAsync(Arg.Any<string>(), Arg.Any<int>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task SearchAsync_WithUnavailableProvider_SkipsProvider()
    {
        // Arrange
        var mockProvider = Substitute.For<ISymbolSearchProvider>();
        mockProvider.Name.Returns("unavailable");
        mockProvider.Priority.Returns(1);
        mockProvider.IsAvailableAsync(Arg.Any<CancellationToken>())
            .Returns(false);

        _service = new SymbolSearchService(
            new[] { mockProvider },
            null,
            new MetadataEnrichmentService());

        var request = new SymbolSearchRequest(Query: "AAPL");

        // Act
        var result = await _service.SearchAsync(request);

        // Assert
        result.Results.Should().BeEmpty();
        _ = mockProvider.DidNotReceive().SearchAsync(Arg.Any<string>(), Arg.Any<int>(), Arg.Any<CancellationToken>());
    }

    #endregion

    #region Details Tests

    [Fact]
    public async Task GetDetailsAsync_WithValidSymbol_ReturnsDetails()
    {
        // Arrange
        var mockProvider = Substitute.For<ISymbolSearchProvider>();
        mockProvider.Name.Returns("test");
        mockProvider.Priority.Returns(1);
        mockProvider.IsAvailableAsync(Arg.Any<CancellationToken>()).Returns(true);
        mockProvider.GetDetailsAsync(new SymbolId("AAPL"), Arg.Any<CancellationToken>())
            .Returns(new SymbolDetails(
                Symbol: "AAPL",
                Name: "Apple Inc.",
                Exchange: "NASDAQ",
                AssetType: "Stock",
                MarketCap: 3000000000000m,
                Source: "test"));

        _service = new SymbolSearchService(
            new[] { mockProvider },
            null,
            new MetadataEnrichmentService());

        // Act
        var result = await _service.GetDetailsAsync("AAPL");

        // Assert
        result.Should().NotBeNull();
        result!.Symbol.Should().Be("AAPL");
        result.Name.Should().Be("Apple Inc.");
        result.MarketCap.Should().Be(3000000000000m);
    }

    [Fact]
    public async Task GetDetailsAsync_WithUnknownSymbol_ReturnsNull()
    {
        // Arrange
        var mockProvider = Substitute.For<ISymbolSearchProvider>();
        mockProvider.Name.Returns("test");
        mockProvider.Priority.Returns(1);
        mockProvider.IsAvailableAsync(Arg.Any<CancellationToken>()).Returns(true);
        mockProvider.GetDetailsAsync(Arg.Any<SymbolId>(), Arg.Any<CancellationToken>())
            .Returns((SymbolDetails?)null);

        _service = new SymbolSearchService(
            new[] { mockProvider },
            null,
            new MetadataEnrichmentService());

        // Act
        var result = await _service.GetDetailsAsync("UNKNOWN");

        // Assert
        result.Should().BeNull();
    }

    [Fact]
    public async Task GetDetailsAsync_QueriesProvidersInPriorityOrder()
    {
        // Arrange
        var callOrder = new List<string>();

        var mockProvider1 = Substitute.For<ISymbolSearchProvider>();
        mockProvider1.Name.Returns("high-priority");
        mockProvider1.Priority.Returns(1);
        mockProvider1.IsAvailableAsync(Arg.Any<CancellationToken>()).Returns(true);
        mockProvider1.GetDetailsAsync(Arg.Any<SymbolId>(), Arg.Any<CancellationToken>())
            .Returns(new SymbolDetails("AAPL", "Apple Inc.", Source: "high-priority")).AndDoes(_ => callOrder.Add("high-priority"));

        var mockProvider2 = Substitute.For<ISymbolSearchProvider>();
        mockProvider2.Name.Returns("low-priority");
        mockProvider2.Priority.Returns(10);
        mockProvider2.IsAvailableAsync(Arg.Any<CancellationToken>()).Returns(true);
        mockProvider2.GetDetailsAsync(Arg.Any<SymbolId>(), Arg.Any<CancellationToken>())
            .Returns(new SymbolDetails("AAPL", "Apple", Source: "low-priority")).AndDoes(_ => callOrder.Add("low-priority"));

        _service = new SymbolSearchService(
            new[] { mockProvider2, mockProvider1 }, // Added in wrong order
            null,
            new MetadataEnrichmentService());

        // Act
        var result = await _service.GetDetailsAsync("AAPL");

        // Assert
        callOrder.Should().HaveCount(1);
        callOrder.First().Should().Be("high-priority"); // Higher priority called first
        result!.Source.Should().Be("high-priority");
    }

    #endregion

    #region Provider Status Tests

    [Fact]
    public async Task GetProvidersAsync_ReturnsAllProviderStatuses()
    {
        // Arrange
        var mockProvider1 = Substitute.For<ISymbolSearchProvider>();
        mockProvider1.Name.Returns("available");
        mockProvider1.DisplayName.Returns("Available Provider");
        mockProvider1.Priority.Returns(1);
        mockProvider1.IsAvailableAsync(Arg.Any<CancellationToken>()).Returns(true);

        var mockProvider2 = Substitute.For<ISymbolSearchProvider>();
        mockProvider2.Name.Returns("unavailable");
        mockProvider2.DisplayName.Returns("Unavailable Provider");
        mockProvider2.Priority.Returns(2);
        mockProvider2.IsAvailableAsync(Arg.Any<CancellationToken>()).Returns(false);

        _service = new SymbolSearchService(
            new[] { mockProvider1, mockProvider2 },
            null,
            new MetadataEnrichmentService());

        // Act
        var providers = await _service.GetProvidersAsync();

        // Assert
        providers.Should().Contain(p => p.Name == "available" && p.Available);
        providers.Should().Contain(p => p.Name == "unavailable" && !p.Available);
    }

    #endregion

    #region Cache Tests

    [Fact]
    public async Task SearchAsync_CachesResults()
    {
        // Arrange
        var callCount = 0;
        var mockProvider = Substitute.For<ISymbolSearchProvider>();
        mockProvider.Name.Returns("test");
        mockProvider.Priority.Returns(1);
        mockProvider.IsAvailableAsync(Arg.Any<CancellationToken>()).Returns(true);
        mockProvider.SearchAsync(Arg.Any<string>(), Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns(new List<SymbolSearchResult>
            {
                new("AAPL", "Apple Inc.", Source: "test", MatchScore: 100)
            }).AndDoes(_ => callCount++);

        _service = new SymbolSearchService(
            new[] { mockProvider },
            null,
            new MetadataEnrichmentService());

        var request = new SymbolSearchRequest(Query: "AAPL");

        // Act - Call twice
        await _service.SearchAsync(request);
        await _service.SearchAsync(request);

        // Assert - Provider should only be called once due to caching
        callCount.Should().Be(1);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SearchAsync_RetriesIncompleteProviderOnTheNextIdenticalQuery(bool healthyPeer)
    {
        var recovering = Substitute.For<ISymbolSearchProvider>();
        recovering.Name.Returns("recovering");
        recovering.IsAvailableAsync(Arg.Any<CancellationToken>()).Returns(true);
        recovering.SearchAsync("TEST", Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromException<IReadOnlyList<SymbolSearchResult>>(new HttpRequestException("Provider offline")),
                Task.FromResult<IReadOnlyList<SymbolSearchResult>>([new("TEST", "Recovered", "XNAS", "Stock")]));

        var healthy = Substitute.For<ISymbolSearchProvider>();
        healthy.Name.Returns("healthy");
        healthy.IsAvailableAsync(Arg.Any<CancellationToken>()).Returns(true);
        healthy.SearchAsync("TEST", Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns(new List<SymbolSearchResult> { new("TESTX", "Other listing", "XNYS", "Stock") });

        _service = new SymbolSearchService(healthyPeer ? [recovering, healthy] : [recovering],
            null, new MetadataEnrichmentService());
        var request = new SymbolSearchRequest("TEST", IncludeFigi: false);

        (await _service.SearchAsync(request)).TotalCount.Should().Be(healthyPeer ? 1 : 0);
        (await _service.SearchAsync(request)).Results.Should().Contain(result => result.Symbol == "TEST");
    }

    [Fact]
    public async Task SearchAsync_CachesConfirmedEmptyResult()
    {
        var provider = Substitute.For<ISymbolSearchProvider>();
        provider.Name.Returns("empty");
        provider.IsAvailableAsync(Arg.Any<CancellationToken>()).Returns(true);
        provider.SearchAsync("UNKNOWN", Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns(Array.Empty<SymbolSearchResult>());
        _service = new SymbolSearchService([provider], null, new MetadataEnrichmentService());
        var request = new SymbolSearchRequest("UNKNOWN", IncludeFigi: false);

        (await _service.SearchAsync(request)).Results.Should().BeEmpty();
        (await _service.SearchAsync(request)).Results.Should().BeEmpty();

        await provider.Received(1).SearchAsync("UNKNOWN", Arg.Any<int>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public void ClearCache_ClearsSearchCache()
    {
        // Arrange
        var mockProvider = Substitute.For<ISymbolSearchProvider>();
        _service = new SymbolSearchService(
            new[] { mockProvider },
            null,
            new MetadataEnrichmentService());

        // Act & Assert - Should not throw
        _service.ClearCache();
    }

    #endregion

    #region Limit Tests

    [Theory]
    [InlineData(0)]
    [InlineData(-5)]
    public async Task Scenario_FreeTierLimitGuard_NonPositiveLimitDoesNotQueryProviders(int limit)
    {
        // Arrange
        var mockProvider = Substitute.For<ISymbolSearchProvider>();
        mockProvider.Name.Returns("finnhub");
        mockProvider.Priority.Returns(1);

        _service = new SymbolSearchService(
            new[] { mockProvider },
            null,
            new MetadataEnrichmentService());

        var request = new SymbolSearchRequest(Query: "AAPL", Limit: limit);

        // Act
        var result = await _service.SearchAsync(request);

        // Assert
        result.Results.Should().BeEmpty();
        result.TotalCount.Should().Be(0);
        result.Sources.Should().BeEmpty();
        result.Query.Should().Be("AAPL");
        _ = mockProvider.DidNotReceive().IsAvailableAsync(Arg.Any<CancellationToken>());
        _ = mockProvider.DidNotReceive().SearchAsync(Arg.Any<string>(), Arg.Any<int>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task SearchAsync_RespectsLimit()
    {
        // Arrange
        var mockProvider = Substitute.For<ISymbolSearchProvider>();
        mockProvider.Name.Returns("test");
        mockProvider.Priority.Returns(1);
        mockProvider.IsAvailableAsync(Arg.Any<CancellationToken>()).Returns(true);
        mockProvider.SearchAsync(Arg.Any<string>(), Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns(new List<SymbolSearchResult>
            {
                new("AAPL", "Apple Inc.", MatchScore: 100),
                new("APLE", "Apple Hospitality REIT", MatchScore: 90),
                new("APLD", "Applied Digital", MatchScore: 80),
                new("APA", "APA Corporation", MatchScore: 70),
                new("APD", "Air Products", MatchScore: 60)
            });

        _service = new SymbolSearchService(
            new[] { mockProvider },
            null,
            new MetadataEnrichmentService());

        var request = new SymbolSearchRequest(Query: "AP", Limit: 3);

        // Act
        var result = await _service.SearchAsync(request);

        // Assert
        result.Results.Should().HaveCount(3);
    }

    #endregion

    #region Error Handling Tests

    [Fact]
    public async Task SearchAsync_WithProviderException_ContinuesWithOtherProviders()
    {
        // Arrange
        var mockProvider1 = Substitute.For<ISymbolSearchProvider>();
        mockProvider1.Name.Returns("failing");
        mockProvider1.Priority.Returns(1);
        mockProvider1.IsAvailableAsync(Arg.Any<CancellationToken>()).Returns(true);
        mockProvider1.SearchAsync(Arg.Any<string>(), Arg.Any<int>(), Arg.Any<CancellationToken>())
            .ThrowsAsync(new HttpRequestException("Network error"));

        var mockProvider2 = Substitute.For<ISymbolSearchProvider>();
        mockProvider2.Name.Returns("working");
        mockProvider2.Priority.Returns(2);
        mockProvider2.IsAvailableAsync(Arg.Any<CancellationToken>()).Returns(true);
        mockProvider2.SearchAsync(Arg.Any<string>(), Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns(new List<SymbolSearchResult>
            {
                new("AAPL", "Apple Inc.", Source: "working", MatchScore: 100)
            });

        _service = new SymbolSearchService(
            new[] { mockProvider1, mockProvider2 },
            null,
            new MetadataEnrichmentService());

        var request = new SymbolSearchRequest(Query: "AAPL");

        // Act
        var result = await _service.SearchAsync(request);

        // Assert - Should still get results from working provider
        result.Results.Should().HaveCount(1);
        result.Sources.Should().Contain("working");
    }

    #endregion

    #region Disposal Tests

    [Fact]
    public async Task SearchAsync_AfterDisposal_ThrowsObjectDisposedException()
    {
        // Arrange
        var mockProvider = Substitute.For<ISymbolSearchProvider>();
        _service = new SymbolSearchService(
            new[] { mockProvider },
            null,
            new MetadataEnrichmentService());
        _service.Dispose();

        // Act & Assert
        await Assert.ThrowsAsync<ObjectDisposedException>(
            () => _service.SearchAsync(new SymbolSearchRequest("AAPL")));
    }

    [Fact]
    public async Task GetDetailsAsync_AfterDisposal_ThrowsObjectDisposedException()
    {
        // Arrange
        var mockProvider = Substitute.For<ISymbolSearchProvider>();
        _service = new SymbolSearchService(
            new[] { mockProvider },
            null,
            new MetadataEnrichmentService());
        _service.Dispose();

        // Act & Assert
        await Assert.ThrowsAsync<ObjectDisposedException>(
            () => _service.GetDetailsAsync("AAPL"));
    }

    [Fact]
    public void Dispose_CalledMultipleTimes_DoesNotThrow()
    {
        // Arrange
        var mockProvider = Substitute.For<ISymbolSearchProvider>();
        _service = new SymbolSearchService(
            new[] { mockProvider },
            null,
            new MetadataEnrichmentService());

        // Act & Assert - Should not throw
        _service.Dispose();
        _service.Dispose();
        _service.Dispose();
    }

    #endregion
}

/// <summary>
/// Unit tests for SymbolSearchResult model.
/// </summary>
public class SymbolSearchResultTests
{
    [Fact]
    public void Constructor_WithMinimalParameters_CreatesValidInstance()
    {
        // Act
        var result = new SymbolSearchResult("AAPL", "Apple Inc.");

        // Assert
        result.Symbol.Should().Be("AAPL");
        result.Name.Should().Be("Apple Inc.");
        result.MatchScore.Should().Be(0);
    }

    [Fact]
    public void Constructor_WithAllParameters_SetsAllProperties()
    {
        // Act
        var result = new SymbolSearchResult(
            Symbol: "AAPL",
            Name: "Apple Inc.",
            Exchange: "NASDAQ",
            AssetType: "Stock",
            Country: "US",
            Currency: "USD",
            Source: "test",
            MatchScore: 100,
            Figi: "BBG000B9XRY4",
            CompositeFigi: "BBG000B9Y5X2");

        // Assert
        result.Symbol.Should().Be("AAPL");
        result.Name.Should().Be("Apple Inc.");
        result.Exchange.Should().Be("NASDAQ");
        result.AssetType.Should().Be("Stock");
        result.Country.Should().Be("US");
        result.Currency.Should().Be("USD");
        result.Source.Should().Be("test");
        result.MatchScore.Should().Be(100);
        result.Figi.Should().Be("BBG000B9XRY4");
        result.CompositeFigi.Should().Be("BBG000B9Y5X2");
    }

    [Fact]
    public void WithExpression_CreatesModifiedCopy()
    {
        // Arrange
        var original = new SymbolSearchResult("AAPL", "Apple Inc.", MatchScore: 50);

        // Act
        var modified = original with { MatchScore = 100 };

        // Assert
        original.MatchScore.Should().Be(50);
        modified.MatchScore.Should().Be(100);
        modified.Symbol.Should().Be("AAPL"); // Other properties unchanged
    }
}

/// <summary>
/// Unit tests for SymbolDetails model.
/// </summary>
public class SymbolDetailsTests
{
    [Fact]
    public void Constructor_WithMinimalParameters_CreatesValidInstance()
    {
        // Act
        var details = new SymbolDetails("AAPL", "Apple Inc.");

        // Assert
        details.Symbol.Should().Be("AAPL");
        details.Name.Should().Be("Apple Inc.");
        details.MarketCap.Should().BeNull();
    }

    [Fact]
    public void Constructor_WithMarketData_SetsMarketProperties()
    {
        // Act
        var details = new SymbolDetails(
            Symbol: "AAPL",
            Name: "Apple Inc.",
            MarketCap: 3000000000000m,
            AverageVolume: 80000000,
            LastPrice: 180.50m,
            Week52High: 200.00m,
            Week52Low: 150.00m);

        // Assert
        details.MarketCap.Should().Be(3000000000000m);
        details.AverageVolume.Should().Be(80000000);
        details.LastPrice.Should().Be(180.50m);
        details.Week52High.Should().Be(200.00m);
        details.Week52Low.Should().Be(150.00m);
    }
}

/// <summary>
/// Unit tests for SymbolSearchRequest model.
/// </summary>
public class SymbolSearchRequestTests
{
    [Fact]
    public void Constructor_WithQueryOnly_UsesDefaultValues()
    {
        // Act
        var request = new SymbolSearchRequest(Query: "AAPL");

        // Assert
        request.Query.Should().Be("AAPL");
        request.Limit.Should().Be(10);
        request.IncludeFigi.Should().BeTrue();
        request.AssetType.Should().BeNull();
        request.Exchange.Should().BeNull();
        request.Provider.Should().BeNull();
    }

    [Fact]
    public void Constructor_WithCustomLimit_SetsLimit()
    {
        // Act
        var request = new SymbolSearchRequest(Query: "AAPL", Limit: 20);

        // Assert
        request.Limit.Should().Be(20);
    }

    [Fact]
    public void Constructor_WithFilters_SetsFilterProperties()
    {
        // Act
        var request = new SymbolSearchRequest(
            Query: "tech",
            AssetType: "ETF",
            Exchange: "NYSE",
            Provider: "finnhub");

        // Assert
        request.AssetType.Should().Be("ETF");
        request.Exchange.Should().Be("NYSE");
        request.Provider.Should().Be("finnhub");
    }
}
