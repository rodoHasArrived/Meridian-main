using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using FluentAssertions;
using Meridian.Contracts.Domain.Enums;
using Meridian.Contracts.SecurityMaster;
using Meridian.Infrastructure.Adapters.Core;
using Meridian.Infrastructure.Adapters.Polygon;
using Meridian.Tests.TestHelpers;
using NSubstitute;

namespace Meridian.Tests.Infrastructure.Providers;

/// <summary>
/// Synthetic-verified reference acquisition scenarios: legacy missing terms, conflicting governed
/// terms and changed identity must never become invented standard option contracts.
/// </summary>
[Trait("Category", "Unit")]
public sealed class PolygonOptionContractResolverTests
{
    private static readonly DateTimeOffset ObservedAt = new(2026, 12, 9, 16, 0, 0, TimeSpan.Zero);
    private static readonly Guid OptionId = Guid.Parse("e84f1e72-1634-4886-964e-6ef19df8f818");
    private static readonly Guid UnderlyingId = Guid.Parse("a4cc563d-a530-470b-b4f4-ebf196b3e350");
    private const string NativeTicker = "O:ACME270115C00100000";

    [Fact]
    public async Task Scenario_LegacyReference_GovernedTermsSupplyMissingContractFacts()
    {
        var reference = Reference();
        foreach (var field in new[] { "type", "underlying_type", "exercise_style", "shares_per_contract" })
            reference.Remove(field);
        var terms = OptionTerms();
        terms["exerciseStyle"] = "European";
        terms["multiplier"] = 10;
        using var session = new Session(reference, Master(Security(terms)));
        using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(10));

        var chain = await session.Provider.GetChainSnapshotAsync("ACME", new DateOnly(2027, 1, 15), ct: cancellation.Token);

        var contract = chain!.Calls.Should().ContainSingle().Subject.Contract;
        contract.Style.Should().Be(OptionStyle.European);
        contract.Multiplier.Should().Be(10);
        contract.InstrumentType.Should().Be(InstrumentType.EquityOption);
        contract.OccSymbol.Should().Be(NativeTicker);
        contract.Currency.Should().Be("USD");
        contract.Exchange.Should().BeEmpty("a data vendor is not a listing exchange");
    }

    [Theory]
    [InlineData("strike", "101")]
    [InlineData("expiry", "\"2027-02-19\"")]
    [InlineData("putCall", "\"Put\"")]
    [InlineData("exerciseStyle", "\"European\"")]
    [InlineData("multiplier", "10")]
    public async Task Scenario_ProviderAndGovernedTermsConflict_NoExpirationIsPublished(string field, string value)
    {
        var terms = OptionTerms();
        terms[field] = JsonNode.Parse(value);
        using var session = new Session(Reference(), Master(Security(terms)));
        using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(10));

        var read = () => session.Provider.GetExpirationsAsync("ACME", cancellation.Token);

        (await read.Should().ThrowAsync<OptionsDataUnavailableException>()).Which.ReasonCode.Should().Be("contract_terms_conflict");
    }

    [Theory]
    [InlineData(true, "adjusted_contract_unsupported")]
    [InlineData(null, "contract_classification_unavailable")]
    public async Task Scenario_LegacyTypeMissing_AdjustedStatusMustBeExplicit(bool? adjusted, string reason)
    {
        var reference = Reference();
        reference.Remove("type");
        var terms = OptionTerms();
        if (adjusted.HasValue)
            terms["isAdjusted"] = adjusted.Value;
        else
            terms.Remove("isAdjusted");
        using var session = new Session(reference, Master(Security(terms)));
        using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(10));

        var read = () => session.Provider.GetExpirationsAsync("ACME", cancellation.Token);

        (await read.Should().ThrowAsync<OptionsDataUnavailableException>()).Which.ReasonCode.Should().Be(reason);
    }

    [Fact]
    public async Task Scenario_StandardizedCfiWithoutPayoffType_DoesNotInventVanillaClassification()
    {
        var reference = Reference();
        reference.Remove("type");
        reference["cfi"] = "OCASPS";
        using var session = new Session(reference);
        using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(10));

        var read = () => session.Provider.GetExpirationsAsync("ACME", cancellation.Token);

        (await read.Should().ThrowAsync<OptionsDataUnavailableException>()).Which.ReasonCode
            .Should().Be("contract_classification_unavailable", "standardization is not proof of a nonbinary payoff");
    }

    [Theory]
    [InlineData("OCASPS", InstrumentType.EquityOption, OptionStyle.American)]
    [InlineData("OCEICS", InstrumentType.IndexOption, OptionStyle.European)]
    public async Task Scenario_ExplicitStandardType_CfiSuppliesDeclaredStyleAndUnderlyingClass(
        string cfi, InstrumentType instrumentType, OptionStyle style)
    {
        var reference = Reference();
        reference.Remove("underlying_type");
        reference.Remove("exercise_style");
        reference["cfi"] = cfi;
        using var session = new Session(reference);
        using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(10));

        var chain = await session.Provider.GetChainSnapshotAsync("ACME", new DateOnly(2027, 1, 15), ct: cancellation.Token);

        chain!.InstrumentType.Should().Be(instrumentType);
        chain.Calls.Should().ContainSingle().Subject.Contract.Style.Should().Be(style);
    }

    [Theory]
    [InlineData("OCEXCS")]
    [InlineData("OCXXXS")]
    public async Task Scenario_UnknownCfiUnderlying_DoesNotDefaultToEquity(string cfi)
    {
        var reference = Reference();
        reference.Remove("underlying_type");
        reference.Remove("exercise_style");
        reference["cfi"] = cfi;
        using var session = new Session(reference);
        using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(10));

        var read = () => session.Provider.GetExpirationsAsync("ACME", cancellation.Token);

        await read.Should().ThrowAsync<OptionsDataUnavailableException>();
    }

    [Fact]
    public async Task Scenario_GovernedUnderlyingPointsElsewhere_ProviderTermsCannotOverrideIt()
    {
        var wrongUnderlying = Underlying() with
        {
            Identifiers = [new(SecurityIdentifierKind.Ticker, "DIFFERENT", true, DateTimeOffset.MinValue)]
        };
        using var session = new Session(Reference(), Master(Security(OptionTerms()), wrongUnderlying));
        using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(10));

        var read = () => session.Provider.GetExpirationsAsync("ACME", cancellation.Token);

        (await read.Should().ThrowAsync<OptionsDataUnavailableException>()).Which.ReasonCode
            .Should().Be("security_master_underlying_unverified");
    }

    [Theory]
    [InlineData("ETF", true)]
    [InlineData("MutualFund", false)]
    public async Task Scenario_GovernedFundUnderlying_OnlyExplicitEtfHasEquityOptionClassification(string fundType, bool supported)
    {
        var reference = Reference();
        reference.Remove("type");
        reference.Remove("underlying_type");
        var underlying = Underlying() with
        {
            AssetClass = SecurityAssetClassNames.InvestmentFund,
            AssetSpecificTerms = JsonSerializer.SerializeToElement(new { fundType })
        };
        using var session = new Session(reference, Master(Security(OptionTerms()), underlying));
        using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(10));

        var read = () => session.Provider.GetChainSnapshotAsync("ACME", new DateOnly(2027, 1, 15), ct: cancellation.Token);

        if (supported)
            (await read())!.InstrumentType.Should().Be(InstrumentType.EquityOption);
        else
            (await read.Should().ThrowAsync<OptionsDataUnavailableException>()).Which.ReasonCode
                .Should().Be("unsupported_contract_classification");
    }

    [Fact]
    public async Task Scenario_UnderlyingIdentifierBecomesValidTomorrow_NotBoundAtReceiptTime()
    {
        var future = Underlying() with
        {
            Identifiers = [new(SecurityIdentifierKind.Ticker, "ACME", true, ObservedAt.AddDays(1))]
        };
        using var session = new Session(Reference(), Master(Security(OptionTerms()), future));
        using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(10));

        var read = () => session.Provider.GetExpirationsAsync("ACME", cancellation.Token);

        (await read.Should().ThrowAsync<OptionsDataUnavailableException>()).Which.ReasonCode
            .Should().Be("security_master_underlying_unverified");
    }

    [Fact]
    public async Task Scenario_GovernedCurrencyConflictsWithUsUniverse_NoUsdSubstitution()
    {
        using var session = new Session(Reference(), Master(Security(OptionTerms()) with { Currency = "EUR" }));
        using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(10));

        var read = () => session.Provider.GetExpirationsAsync("ACME", cancellation.Token);

        (await read.Should().ThrowAsync<OptionsDataUnavailableException>()).Which.ReasonCode
            .Should().Be("unsupported_contract_currency");
    }

    [Theory]
    [InlineData(false, "security_master_identity_conflict")]
    [InlineData(true, "security_master_revision_conflict")]
    public async Task Scenario_IdentifierResolutionChangesDuringRead_NoMixedTermsAreAdmitted(bool sameId, string reason)
    {
        var security = Security(OptionTerms());
        var master = Master(security);
        master.GetByIdentifierAsync(SecurityIdentifierKind.OccOptionSymbol, NativeTicker[2..], null,
                Arg.Any<CancellationToken>(), null)
            .Returns(security with { SecurityId = sameId ? OptionId : UnderlyingId, Version = sameId ? 2 : 1 });
        using var session = new Session(Reference(), master);
        using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(10));

        var read = () => session.Provider.GetExpirationsAsync("ACME", cancellation.Token);

        (await read.Should().ThrowAsync<OptionsDataUnavailableException>()).Which.ReasonCode.Should().Be(reason);
    }

    [Fact]
    public async Task Scenario_SecurityMasterUnavailable_OnlySanitizedOutcomeEscapes()
    {
        var master = Substitute.For<ISecurityMasterQueryService>();
        master.GetByIdentifierAsync(Arg.Any<SecurityIdentifierKind>(), Arg.Any<string>(), Arg.Any<string?>(),
                Arg.Any<CancellationToken>(), null)
            .Returns<Task<SecurityDetailDto?>>(_ => throw new HttpRequestException("https://private.invalid/?apiKey=fixture-sensitive"));
        using var session = new Session(Reference(), master);
        using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(10));

        var read = () => session.Provider.GetExpirationsAsync("ACME", cancellation.Token);

        var error = (await read.Should().ThrowAsync<OptionsDataUnavailableException>()).Which;
        error.ReasonCode.Should().Be("security_master_unavailable");
        error.ToString().Should().NotContain("fixture-sensitive").And.NotContain("private.invalid");
    }

    [Fact]
    public async Task Scenario_CancelledSecurityMasterRead_CancellationRemainsCancellation()
    {
        using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var master = Substitute.For<ISecurityMasterQueryService>();
        master.GetByIdentifierAsync(Arg.Any<SecurityIdentifierKind>(), Arg.Any<string>(), Arg.Any<string?>(),
                Arg.Any<CancellationToken>(), null)
            .Returns<Task<SecurityDetailDto?>>(_ =>
            {
                cancellation.Cancel();
                throw new OperationCanceledException(cancellation.Token);
            });
        using var session = new Session(Reference(), master);

        var read = () => session.Provider.GetExpirationsAsync("ACME", cancellation.Token);

        await read.Should().ThrowAsync<OperationCanceledException>();
    }

    private static ISecurityMasterQueryService Master(SecurityDetailDto security, SecurityDetailDto? underlying = null)
    {
        var master = Substitute.For<ISecurityMasterQueryService>();
        master.GetByIdentifierAsync(Arg.Any<SecurityIdentifierKind>(), Arg.Any<string>(), Arg.Any<string?>(),
            Arg.Any<CancellationToken>(), null).Returns(security);
        master.GetByIdAsync(UnderlyingId, Arg.Any<CancellationToken>()).Returns(underlying ?? Underlying());
        return master;
    }

    private static SecurityDetailDto Security(JsonObject terms) => new(OptionId, SecurityAssetClassNames.Option,
        SecurityStatusDto.Active, "Synthetic ACME call", "USD", JsonSerializer.SerializeToElement(new { }),
        JsonSerializer.SerializeToElement(terms), [], [], 1, DateTimeOffset.MinValue, null);

    private static SecurityDetailDto Underlying() => new(UnderlyingId, SecurityAssetClassNames.Equity,
        SecurityStatusDto.Active, "Synthetic ACME equity", "USD", JsonSerializer.SerializeToElement(new { }),
        JsonSerializer.SerializeToElement(new { }),
        [new(SecurityIdentifierKind.Ticker, "ACME", true, DateTimeOffset.MinValue)], [], 1, DateTimeOffset.MinValue, null);

    private static JsonObject OptionTerms() => new()
    {
        ["underlyingId"] = UnderlyingId.ToString(),
        ["expiry"] = "2027-01-15",
        ["putCall"] = "Call",
        ["strike"] = 100,
        ["multiplier"] = 100,
        ["exerciseStyle"] = "American",
        ["isAdjusted"] = false
    };

    private static JsonObject Reference() => new()
    {
        ["ticker"] = NativeTicker,
        ["underlying_ticker"] = "ACME",
        ["expiration_date"] = "2027-01-15",
        ["contract_type"] = "call",
        ["exercise_style"] = "american",
        ["strike_price"] = 100,
        ["shares_per_contract"] = 100,
        ["type"] = "standard",
        ["underlying_type"] = "equity"
    };

    private sealed class Session : IDisposable
    {
        private readonly HttpClient _http;
        public PolygonOptionsChainProvider Provider { get; }

        public Session(JsonObject reference, ISecurityMasterQueryService? master = null)
        {
            var nanos = ObservedAt.ToUnixTimeMilliseconds() * 1_000_000;
            var handler = new StubHttpMessageHandler(request =>
            {
                request.Method.Should().Be(HttpMethod.Get);
                var row = request.RequestUri!.AbsolutePath.StartsWith("/v3/reference/", StringComparison.Ordinal)
                    ? reference.DeepClone()
                    : new JsonObject
                    {
                        ["details"] = new JsonObject
                        {
                            ["ticker"] = NativeTicker,
                            ["contract_type"] = "call",
                            ["expiration_date"] = "2027-01-15",
                            ["strike_price"] = 100
                        },
                        ["underlying_asset"] = new JsonObject
                        {
                            ["ticker"] = "ACME",
                            ["price"] = 103,
                            ["last_updated"] = nanos,
                            ["timeframe"] = "REAL-TIME"
                        },
                        ["last_quote"] = new JsonObject
                        {
                            ["bid"] = 3.5m,
                            ["ask"] = 4m,
                            ["bid_size"] = 2,
                            ["ask_size"] = 3,
                            ["last_updated"] = nanos,
                            ["timeframe"] = "REAL-TIME"
                        }
                    };
                var body = new JsonObject { ["status"] = "OK", ["results"] = new JsonArray(row) };
                return new(HttpStatusCode.OK) { Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json") };
            });
            _http = new HttpClient(handler);
            Provider = new(Substitute.For<IHttpClientFactory>(), new string('x', 32), _http,
                securityMaster: master, timeProvider: new FixedTimeProvider());
        }

        public void Dispose() => _http.Dispose();
    }

    private sealed class FixedTimeProvider : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => ObservedAt.AddSeconds(1);
    }
}
