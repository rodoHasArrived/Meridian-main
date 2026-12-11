using FluentAssertions;
using Meridian.Contracts.Domain.Models;
using Meridian.Infrastructure.Adapters.Declarative;
using Xunit;
using static Meridian.Tests.Infrastructure.Providers.Declarative.DeclarativeConnectorFixtures;

namespace Meridian.Tests.Infrastructure.Providers.Declarative;

/// <summary>
/// The authoring loop of a configuration-only provider: a definition is run against pasted sample
/// responses through the production admission pipeline, with no network, secret or registration.
/// </summary>
public sealed class DeclarativeConnectorPreviewTests
{
    private static readonly DateOnly From = new(2026, 1, 5);
    private static readonly DateOnly To = new(2026, 1, 9);

    [Fact]
    public async Task Preview_FollowsPagination_AdmitsBars_AndMasksTheCredential()
    {
        var pages = new[]
        {
            Page("p2", Row("2026-01-05", 100m, 102.5m, 99.5m, 101.25m, 1_000_000)),
            Page(null, Row("2026-01-06", 101.25m, 103m, 100m, 102m, 1_200_000))
        };

        var result = await DeclarativeConnectorPreview.RunAsync(new(AcmeDefinition, "AAPL", From, To, pages));

        result.Valid.Should().BeTrue();
        result.ConnectorId.Should().Be("acme-prices");
        result.DefinitionRevision.Should().StartWith("sha256:");
        result.Outcome.Should().Be("complete");
        result.Error.Should().BeNull();
        result.Requests!.Select(static r => r.Url).Should().SatisfyRespectively(
            first => first.Should().StartWith("https://api.acme.example/v1/prices/AAPL?start=2026-01-05&end=2026-01-09&interval=1d"),
            second => second.Should().EndWith("&cursor=p2"));
        result.Requests.Should().OnlyContain(static r => r.CredentialAttached, "bearer authentication is attached to every request");
        result.Bars!.Select(static b => (b.SessionDate, b.Close, b.PriceBasis)).Should().Equal(
            (new DateOnly(2026, 1, 5), 101.25m, HistoricalPriceBasis.Raw), (new DateOnly(2026, 1, 6), 102m, HistoricalPriceBasis.Raw));
        result.Bars.Should().OnlyContain(static b => b.Source == DeclarativeConnectorPreview.PreviewInstanceId);
        result.UnusedSamplePages.Should().Be(0);
    }

    [Fact]
    public async Task Preview_ReportsEveryRefusalWithItsCode()
    {
        var page = Page(null,
            Row("2026-01-05", 100m, 102.5m, 99.5m, 101.25m, 1_000_000),
            Row("2026-01-06", 101.25m, 103m, 100m, 102m, 1_200_000, ticker: "MSFT"),
            Row("2026-01-07", 101.25m, 103m, 100m, 102m, 1_200_000, ccy: "EUR"),
            Row("2026-01-08", 101.25m, 99m, 100m, 102m, 1_200_000),
            Row("2026-01-09", 101.25m, 103m, 100m, "n/a", 1_200_000));

        var result = await DeclarativeConnectorPreview.RunAsync(new(AcmeDefinition, "AAPL", From, To, [page, Page(null)]));

        result.Outcome.Should().Be("partial");
        result.Bars.Should().ContainSingle(static b => b.SessionDate == new DateOnly(2026, 1, 5));
        result.RejectionsByCode.Should().Equal(new Dictionary<string, int>
        {
            ["currency-mismatch"] = 1,
            ["instrument-mismatch"] = 1,
            ["non-numeric"] = 1,
            ["ohlc-inconsistent"] = 1
        });
        result.Rejections.Should().HaveCount(4);
        result.UnusedSamplePages.Should().Be(1, "the first page ended pagination");
    }

    [Fact]
    public async Task Preview_OfAQueryAuthenticatedDefinition_NeverShowsACredentialValue()
    {
        var definition = AcmeDefinition.Replace(
            "\"authentication\": { \"type\": \"bearer\", \"secretReference\": \"acme-api-key\" }",
            "\"authentication\": { \"type\": \"query\", \"name\": \"apikey\", \"secretReference\": \"acme-api-key\" }",
            StringComparison.Ordinal);
        definition.Should().NotBe(AcmeDefinition);

        var result = await DeclarativeConnectorPreview.RunAsync(new(definition, "AAPL", From, To, [GoodPage]));

        result.Valid.Should().BeTrue(string.Join("; ", result.Diagnostics.Select(static d => d.Message)));
        var url = result.Requests.Should().ContainSingle().Subject.Url;
        url.Should().Contain("apikey=***").And.NotContain("placeholder");
    }

    [Fact]
    public async Task Preview_WithTooFewSamplePages_FailsExplicitly_AndKeepsWhatWasRead()
    {
        var result = await DeclarativeConnectorPreview.RunAsync(new(AcmeDefinition, "AAPL", From, To,
            [Page("p2", Row("2026-01-05", 100m, 102.5m, 99.5m, 101.25m, 1_000_000))]));

        result.Valid.Should().BeTrue();
        result.Outcome.Should().Be("failed");
        result.RejectionsByCode.Should().ContainKey("transport-failed");
        result.Bars.Should().BeEmpty("a partially read paginated response is not admitted");
        result.Requests.Should().HaveCount(2);
        result.Error.Should().NotBeNullOrWhiteSpace();
    }

    [Theory]
    [InlineData("http://api.acme.example", "insecure-scheme")]
    [InlineData("https://127.0.0.1", "private-network")]
    public async Task Preview_RefusesDefinitionsRegistrationWouldRefuse(string baseUrl, string expectedCodeFragment)
    {
        var definition = AcmeDefinition.Replace("https://api.acme.example", baseUrl, StringComparison.Ordinal);

        var result = await DeclarativeConnectorPreview.RunAsync(new(definition, "AAPL", From, To, [GoodPage]));

        result.Valid.Should().BeFalse();
        result.Diagnostics.Should().Contain(d => d.Code == expectedCodeFragment);
        result.Requests.Should().BeNull("nothing is requested for an invalid definition");
    }

    [Fact]
    public async Task Preview_ValidatesItsOwnInputs()
    {
        var result = await DeclarativeConnectorPreview.RunAsync(new(null, " ", To, From, []));

        result.Valid.Should().BeFalse();
        result.Diagnostics.Select(static d => d.Code).Should().BeEquivalentTo("required", "required", "invalid-range", "required");
    }
}
