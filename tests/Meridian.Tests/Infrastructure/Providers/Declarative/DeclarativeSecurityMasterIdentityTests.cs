using System.Text.Json;
using FluentAssertions;
using Meridian.Application.Backfill;
using Meridian.Contracts.SecurityMaster;
using Meridian.Infrastructure.Adapters.Declarative;
using Meridian.ProviderSdk.Declarative;
using NSubstitute;
using Xunit;
using static Meridian.Tests.Infrastructure.Providers.Declarative.DeclarativeConnectorFixtures;

namespace Meridian.Tests.Infrastructure.Providers.Declarative;

/// <summary>
/// Declarative instances that load their identifier windows from Security Master at acquisition
/// time: the recorded provider symbols decide what is requested, conflicts with configured windows
/// are refused, and an instance that needs Security Master is never activated without it.
/// </summary>
public sealed class DeclarativeSecurityMasterIdentityTests
{
    private static readonly DateTimeOffset Rename = new(2026, 1, 7, 0, 0, 0, TimeSpan.Zero);

    private static SecurityDetailDto Meta(params SecurityIdentifierDto[] identifiers)
        => new(Guid.NewGuid(), "Equity", SecurityStatusDto.Active, "Meta Platforms", "USD",
            JsonDocument.Parse("{}").RootElement, JsonDocument.Parse("{}").RootElement,
            [new SecurityIdentifierDto(SecurityIdentifierKind.Ticker, "META", true, DateTimeOffset.UnixEpoch), .. identifiers],
            [], 1, DateTimeOffset.UnixEpoch, null);

    private static SecurityIdentifierDto ProviderSymbol(string value, DateTimeOffset from, DateTimeOffset? to = null, string provider = "acme-prices")
        => new(SecurityIdentifierKind.ProviderSymbol, value, false, from, to, Provider: provider);

    private static SecurityMasterInstrumentWindowSource Source(SecurityDetailDto? detail)
    {
        var securities = Substitute.For<ISecurityIdentityQueryService>();
        securities.GetByIdentifierAsync(SecurityIdentifierKind.Ticker, "META", null, Arg.Any<CancellationToken>(), Arg.Any<DateTimeOffset?>())
            .Returns(detail);
        return new SecurityMasterInstrumentWindowSource(securities);
    }

    private static SecurityDetailDto RenamedMeta() => Meta(
        ProviderSymbol("FB", new DateTimeOffset(2012, 5, 18, 0, 0, 0, TimeSpan.Zero), Rename),
        ProviderSymbol("META", Rename));

    [Fact]
    public async Task WindowSource_ReturnsTheInstancesProviderSymbols_FromSecurityMaster()
    {
        var windows = await Source(RenamedMeta()).GetWindowsAsync("META", ["acme-us", "acme-prices"]);
        var unknown = await Source(null).GetWindowsAsync("META", ["acme-us"]);

        windows.Select(w => (w.ProviderSymbol, w.EffectiveFrom, w.EffectiveTo, w.Origin)).Should().Equal(
            ("FB", new DateOnly(2012, 5, 18), new DateOnly(2026, 1, 6), "security-master"),
            ("META", new DateOnly(2026, 1, 7), (DateOnly?)null, "security-master"));
        unknown.Should().BeEmpty();
    }

    [Fact]
    public async Task SecurityMasterInstance_PresentsTheRecordedIdentifierForEachSession()
    {
        var handler = new StubHandler(request => StubHandler.Ok(request.RequestUri!.AbsolutePath.EndsWith("/FB", StringComparison.Ordinal)
            ? Page(null, Row("2026-01-06", 100m, 101m, 99m, 100.5m, 1000, ticker: "FB"))
            : Page(null, Row("2026-01-07", 101m, 103m, 100m, 102m, 1200, ticker: "META"))));
        using var runtime = new DeclarativeConnectorRuntime(
            new DictionarySecretResolver(new Dictionary<string, string> { ["acme-api-key"] = "k" }), _ => handler,
            enableResilience: false, instrumentWindows: Source(RenamedMeta()));
        var report = runtime.Discover([Instance("acme-us") with { InstrumentSource = "securityMaster", UnmappedInstruments = "refuse" }],
            Definitions(("acme.json", AcmeDefinition)));
        using var provider = runtime.Activate(report.Instances.Single(), out var failure)!;

        var acquisition = await provider.AcquireAsync("META", new DateOnly(2026, 1, 6), new DateOnly(2026, 1, 7));

        failure.Should().BeNull();
        handler.Requests.Select(r => r.Uri.AbsolutePath).Should().Equal("/v1/prices/FB", "/v1/prices/META");
        acquisition.Bars.Should().HaveCount(2).And.OnlyContain(b => b.Symbol == "META");
        acquisition.ProviderSymbol.Should().Be("FB@2026-01-06..2026-01-06;META@2026-01-07..2026-01-07");
        report.Instances.Single().InstanceSettings.Should().Contain("source=security-master",
            "loading identity from Security Master is part of the instance revision");
    }

    [Fact]
    public async Task SecurityMasterWindowsThatConflictWithConfiguredWindows_AreRefused_AndNothingIsRequested()
    {
        var handler = StubHandler.Json(GoodPage);
        using var runtime = new DeclarativeConnectorRuntime(
            new DictionarySecretResolver(new Dictionary<string, string> { ["acme-api-key"] = "k" }), _ => handler,
            enableResilience: false, instrumentWindows: Source(RenamedMeta()));
        var report = runtime.Discover(
            [Instance("acme-us") with { InstrumentSource = "securityMaster", InstrumentMap = [new("META", "META", "2025-01-01")] }],
            Definitions(("acme.json", AcmeDefinition)));
        using var provider = runtime.Activate(report.Instances.Single(), out _)!;

        var act = () => provider.AcquireAsync("META", new DateOnly(2026, 1, 5), new DateOnly(2026, 1, 9));

        var thrown = await act.Should().ThrowAsync<DeclarativeResponseRejectedException>();
        thrown.Which.Acquisition!.Rejections.Should().ContainSingle(r => r.Code == "ambiguous-instrument-mapping");
        handler.Requests.Should().BeEmpty();
    }

    [Fact]
    public void InstanceThatNeedsSecurityMaster_IsNotActivatedWithoutIt_AndResolutionSaysWhy()
    {
        using var runtime = Runtime(StubHandler.Json(GoodPage), ("acme-api-key", "k"));
        var report = runtime.Discover([Instance("acme-us") with { InstrumentSource = "securityMaster" }],
            Definitions(("acme.json", AcmeDefinition)));

        var provider = runtime.Activate(report.Instances.Single(), out var failure);
        var candidate = runtime.DescribeCandidates(report).Single();

        provider.Should().BeNull();
        failure!.Diagnostics.Should().ContainSingle(d => d.Code == "instrument-source-unavailable");
        candidate.State.Should().Be("inactive");
    }

    [Fact]
    public void UnknownInstrumentSource_IsRejected()
    {
        using var runtime = Runtime(StubHandler.Json(GoodPage), ("acme-api-key", "k"));

        var report = runtime.Discover([Instance("acme-us") with { InstrumentSource = "guesswork" }],
            Definitions(("acme.json", AcmeDefinition)));

        report.Failures.Should().ContainSingle().Which.Diagnostics.Should().Contain(d => d.Code == "invalid-instrument-source");
    }
}
