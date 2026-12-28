using FluentAssertions;
using Meridian.Contracts.SecurityMaster;
using Meridian.Infrastructure.Adapters.Declarative;
using Meridian.Infrastructure.Adapters.NewYorkFed;
using Meridian.ProviderSdk.Declarative;
using Meridian.Tests.Infrastructure.Providers.Declarative;
using Xunit;
using static Meridian.Tests.Infrastructure.Providers.Declarative.DeclarativeConnectorFixtures;

namespace Meridian.Tests.Integration;

/// <summary>Public, credential-free checks against a completed week with five publication dates.</summary>
[Trait("Category", "Integration")]
[Trait("Category", "LiveProvider")]
public sealed class PublicReferenceRateLiveTests
{
    private static readonly DateOnly Monday = new(2026, 6, 1);
    private static readonly DateOnly Friday = Monday.AddDays(4);

    [Fact]
    public async Task Valet_ShippedConnectorReturnsCorraAsCadPercent()
    {
        using var runtime = new DeclarativeConnectorRuntime(new DictionarySecretResolver(new Dictionary<string, string>()));
        var bank = Instance("cad-overnight", definitionPath: ShippedDefinitionPath("bank-of-canada-corra.json"))
            with
        { PermittedUses = ["valuation"] };
        var report = runtime.Discover([bank]);
        report.Failures.Should().BeEmpty();
        var descriptor = report.Instances.Single();
        descriptor.Spec.AuthenticationType.Should().Be(DeclarativeAuthenticationType.None);
        descriptor.Spec.BaseUri.AbsoluteUri.Should().Be("https://www.bankofcanada.ca/");
        using var source = new DeclarativeReferenceRateSource(descriptor, runtime);

        var rows = await source.GetRateObservationsAsync("CORRA", Monday, Friday);

        rows.Select(row => row.ObservationDate).Should().Equal(Enumerable.Range(0, 5).Select(Monday.AddDays));
        rows.Should().OnlyContain(row => row.SeriesId == "CORRA" && row.Currency == "CAD"
            && row.Unit == SecurityRateUnit.Percent && row.Value > 0m && row.PublishedAt == null);
    }

    [Fact]
    public async Task NewYorkFed_MarginBenchmarkReadsTheSofrIndexAsLevels()
    {
        NewYorkFedReferenceRateProvider.BaseAddress.Should().Be("https://markets.newyorkfed.org/api/rates/");
        using var http = new HttpClient(DeclarativeConnectorRuntime.CreateGuardedHandler(allowPrivateNetwork: false))
        {
            Timeout = TimeSpan.FromSeconds(30)
        };
        var source = new NewYorkFedReferenceRateProvider(http);

        var rows = await source.GetSofrIndexLevelsAsync(Monday, Friday);

        rows.Select(row => row.ObservationDate).Should().Equal(Enumerable.Range(0, 5).Select(Monday.AddDays));
        rows.Should().OnlyContain(row => row.SeriesId == "SOFRINDEX" && row.Currency == "USD"
            && row.Unit == SecurityRateUnit.IndexLevel && row.Value > 0m && row.PublishedAt == null);
        rows.Select(row => row.Value).Should().BeInAscendingOrder().And.OnlyHaveUniqueItems();
    }
}
