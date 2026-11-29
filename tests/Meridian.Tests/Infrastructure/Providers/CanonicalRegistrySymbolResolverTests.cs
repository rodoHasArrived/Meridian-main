using FluentAssertions;
using Meridian.Contracts.Catalog;
using Meridian.Infrastructure.Adapters.Core.SymbolResolution;
using Meridian.Tests.TestHelpers;
using NSubstitute;
using Xunit;

namespace Meridian.Tests.Infrastructure.Providers;

/// <summary>
/// Tests the canonical resolution spine: the registry answers first, inner resolutions
/// are learned back into the registry, and misses stay honest (null, not guesses).
/// </summary>
public sealed class CanonicalRegistrySymbolResolverTests
{
    [Fact]
    public async Task MapSymbolAsync_ProviderRollout_ChangesOnlySelectedOutboundProvider()
    {
        var registry = CanonicalSymbolRegistrySubstitutes.Unresolved();
        registry.TryResolveWithProvider("BRK.B", "canonical").Returns("BRK.B");
        registry.GetProviderSymbol("BRK.B", "yahoo").Returns("BRK-B");
        registry.GetProviderSymbol("BRK.B", "alpaca").Returns("BRK.B");
        var inner = Substitute.For<ISymbolResolver>();
        inner.MapSymbolAsync("BRK.B", "canonical", Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns("legacy-value");
        using var resolver = new CanonicalRegistrySymbolResolver(registry, inner,
            mode: SymbolResolutionMode.Compare,
            providerModes: new Dictionary<string, SymbolResolutionMode> { ["yahoo"] = SymbolResolutionMode.Canonical });

        (await resolver.MapSymbolAsync("BRK.B", "canonical", "yahoo")).Should().Be("BRK-B");
        (await resolver.MapSymbolAsync("BRK.B", "canonical", "alpaca")).Should().Be("legacy-value");
        resolver.GetProviderMode("interactive-brokers").Should().Be(SymbolResolutionMode.Compare);
    }

    [Fact]
    public void ProviderRollout_RecognizesIbAliases_AndCopiesStartupModes()
    {
        var modes = new Dictionary<string, SymbolResolutionMode> { ["ib"] = SymbolResolutionMode.Canonical };
        using var resolver = new CanonicalRegistrySymbolResolver(CanonicalSymbolRegistrySubstitutes.Unresolved(),
            mode: SymbolResolutionMode.Compare, providerModes: modes);
        modes["ib"] = SymbolResolutionMode.Legacy;

        resolver.GetProviderMode("Interactive-Brokers").Should().Be(SymbolResolutionMode.Canonical);
        resolver.GetProviderMode("polygon").Should().Be(SymbolResolutionMode.Compare);
    }

    [Fact]
    public async Task MapSymbolAsync_RegistryHit_AnswersWithoutInnerResolver()
    {
        var registry = CanonicalSymbolRegistrySubstitutes.Unresolved();
        registry.TryResolveWithProvider("aapl.us", "stooq").Returns("AAPL");
        var inner = Substitute.For<ISymbolResolver>();
        var resolver = new CanonicalRegistrySymbolResolver(registry, inner);

        var mapped = await resolver.MapSymbolAsync("aapl.us", "stooq", "polygon");

        mapped.Should().Be("AAPL");
        inner.ReceivedCalls().Should().BeEmpty();
    }

    [Fact]
    public async Task ResolveAsync_RegistryMiss_DelegatesAndLearnsIntoRegistry()
    {
        var registry = CanonicalSymbolRegistrySubstitutes.Unresolved();
        registry.GetDefinition(Arg.Any<string>()).Returns((CanonicalSymbolDefinition?)null);
        CanonicalSymbolDefinition? learned = null;
        registry.RegisterAsync(Arg.Any<CanonicalSymbolDefinition>(), Arg.Any<CancellationToken>())
            .Returns(Task.CompletedTask).AndDoes(callInfo => { var definition = callInfo.ArgAt<CanonicalSymbolDefinition>(0); learned = definition; });

        var inner = Substitute.For<ISymbolResolver>();
        inner.ResolveAsync("AAPL", null, Arg.Any<CancellationToken>())
            .Returns(new SymbolResolution("AAPL", Figi: "BBG000B9XRY4", Isin: "US0378331005", Exchange: "NASDAQ", Currency: "USD"));
        var resolver = new CanonicalRegistrySymbolResolver(registry, inner);

        var resolution = await resolver.ResolveAsync("AAPL");

        resolution.Should().NotBeNull();
        learned.Should().NotBeNull("inner resolutions must converge back onto the canonical registry");
        learned!.Canonical.Should().Be("AAPL");
        learned.Figi.Should().Be("BBG000B9XRY4");
        learned.Isin.Should().Be("US0378331005");
    }

    [Fact]
    public async Task ResolveAsync_RegistryHit_ReturnsDefinitionWithoutInner()
    {
        var registry = CanonicalSymbolRegistrySubstitutes.Unresolved();
        registry.GetDefinition("AAPL").Returns(new CanonicalSymbolDefinition
        {
            Canonical = "AAPL",
            DisplayName = "Apple Inc.",
            Figi = "BBG000B9XRY4",
            Exchange = "NASDAQ",
            Currency = "USD"
        });
        var inner = Substitute.For<ISymbolResolver>();
        var resolver = new CanonicalRegistrySymbolResolver(registry, inner);

        var resolution = await resolver.ResolveAsync("AAPL");

        resolution.Should().NotBeNull();
        resolution!.Ticker.Should().Be("AAPL");
        resolution.Figi.Should().Be("BBG000B9XRY4");
        inner.ReceivedCalls().Should().BeEmpty();
    }

    [Fact]
    public async Task MapSymbolAsync_MissWithoutInner_ReturnsNullInsteadOfGuessing()
    {
        var registry = CanonicalSymbolRegistrySubstitutes.Unresolved();
        var resolver = new CanonicalRegistrySymbolResolver(registry);

        var mapped = await resolver.MapSymbolAsync("UNKNOWN", "stooq", "polygon");

        mapped.Should().BeNull();
    }

    [Fact]
    public async Task MapSymbolAsync_RegistryHit_ReturnsTargetProviderSymbol()
    {
        var registry = CanonicalSymbolRegistrySubstitutes.Unresolved();
        registry.TryResolveWithProvider("BRK-B", "yahoo").Returns("BRK.B");
        registry.GetProviderSymbol("BRK.B", "stooq").Returns("brk-b.us");
        var inner = Substitute.For<ISymbolResolver>();
        using var resolver = new CanonicalRegistrySymbolResolver(registry, inner);

        var mapped = await resolver.MapSymbolAsync("BRK-B", "yahoo", "stooq");

        mapped.Should().Be("brk-b.us");
        inner.ReceivedCalls().Should().BeEmpty();
    }

    [Fact]
    public async Task ResolveAsync_InnerProviderSymbols_AreLearnedWithProviderScope()
    {
        var registry = CanonicalSymbolRegistrySubstitutes.Unresolved();
        registry.GetDefinition("BRK.B").Returns((CanonicalSymbolDefinition?)null);
        CanonicalSymbolDefinition? learned = null;
        registry.RegisterAsync(Arg.Any<CanonicalSymbolDefinition>(), Arg.Any<CancellationToken>())
            .Returns(Task.CompletedTask).AndDoes(callInfo => { var definition = callInfo.ArgAt<CanonicalSymbolDefinition>(0); learned = definition; });
        var resolution = new SymbolResolution("BRK.B");
        resolution.ProviderSymbols["yahoo"] = "BRK-B";
        resolution.ProviderSymbols["stooq"] = "brk-b.us";
        var inner = Substitute.For<ISymbolResolver>();
        inner.ResolveAsync("BRK.B", null, Arg.Any<CancellationToken>()).Returns(resolution);
        using var resolver = new CanonicalRegistrySymbolResolver(registry, inner);

        await resolver.ResolveAsync("BRK.B");

        learned.Should().NotBeNull();
        learned!.ProviderSymbols["yahoo"].Symbol.Should().Be("BRK-B");
        learned.ProviderSymbols["yahoo"].Source.Should().Be(SymbolMappingSources.OpenFigi);
        learned.ProviderSymbols["stooq"].Symbol.Should().Be("brk-b.us");
    }

    [Fact]
    public async Task MapSymbolAsync_CompareMode_ReportsMismatchAndReturnsLegacyResult()
    {
        var securityId = Guid.NewGuid();
        var registry = CanonicalSymbolRegistrySubstitutes.Unresolved();
        registry.TryResolveWithProvider("BRK-B", "yahoo").Returns("BRK.B");
        registry.GetProviderSymbol("BRK.B", "stooq").Returns("brk-b.us");
        registry.GetDefinition("BRK-B").Returns(new CanonicalSymbolDefinition
        {
            Canonical = "BRK.B",
            SecurityId = securityId
        });
        var inner = Substitute.For<ISymbolResolver>();
        inner.MapSymbolAsync("BRK-B", "yahoo", "stooq", Arg.Any<CancellationToken>())
            .Returns("legacy-brk.us");
        SymbolResolutionMismatch? mismatch = null;
        using var resolver = new CanonicalRegistrySymbolResolver(
            registry,
            inner,
            mode: SymbolResolutionMode.Compare,
            mismatchObserver: observed => mismatch = observed);

        var mapped = await resolver.MapSymbolAsync("BRK-B", "yahoo", "stooq");

        mapped.Should().Be("legacy-brk.us");
        mismatch.Should().NotBeNull();
        mismatch!.CanonicalResult.Should().Be("brk-b.us");
        mismatch.LegacyResult.Should().Be("legacy-brk.us");
        mismatch.SecurityId.Should().Be(securityId);
    }
}
