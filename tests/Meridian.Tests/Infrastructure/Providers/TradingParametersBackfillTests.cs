using System.Net;
using System.Text.Json;
using FluentAssertions;
using Meridian.Application.SecurityMaster;
using Meridian.Contracts.SecurityMaster;
using Meridian.FSharp.SecurityMasterInterop;
using Meridian.Infrastructure.Adapters.Polygon;
using Meridian.Storage.SecurityMaster;
using Meridian.Tests.TestHelpers;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using NSubstitute.ExceptionExtensions;
using Outcome = Meridian.Infrastructure.Adapters.Polygon.TradingParametersBackfillOutcome;

namespace Meridian.Tests.Infrastructure.Providers;

[Trait("Category", "Unit")]
public sealed class TradingParametersBackfillTests
{
    private const string Overview = """
        {"status":"OK","results":{"ticker":"ABC.A","active":true,"market":"stocks","currency_name":"usd",
        "primary_exchange":"XNAS","composite_figi":"BBG000ABC123","round_lot":100}}
        """;
    private static readonly DateTimeOffset Start = DateTimeOffset.UtcNow.AddDays(-5);
    private static readonly SecurityIdentifierDto Ticker = new(SecurityIdentifierKind.Ticker, "ABC.A", false, Start, Provider: "polygon");
    private readonly ISecurityMasterQueryService _query = Substitute.For<ISecurityMasterQueryService>();
    private readonly ISecurityMasterAmender _amender = Substitute.For<ISecurityMasterAmender>();
    private readonly ISecurityResolver _resolver = Substitute.For<ISecurityResolver>();
    private readonly Guid _id = Guid.NewGuid();
    private readonly SecurityProjectionRecord _original;
    private SecurityDetailDto _current;
    private int _calls;
    private string? _url;
    private string? _auth;

    public TradingParametersBackfillTests()
    {
        var create = new CreateSecurityRequest(_id, "Equity",
            JsonSerializer.SerializeToElement(new
            {
                displayName = "ABC Class A",
                currency = "USD",
                issuerName = "ABC",
                primaryListingMic = "XNAS",
                lotSize = 1,
                tickSize = 0.01m,
                settlementCycleDays = 1
            }),
            JsonSerializer.SerializeToElement(new { shareClass = "Common" }),
            [new(SecurityIdentifierKind.InternalCode, "CODE", true, Start), Ticker,
                new(SecurityIdentifierKind.Figi, "BBG000ABC123", false, Start, Provider: "polygon")],
            Start, "fixture", "steward", null, null);
        var result = SecurityMasterCommandFacade.Create(SecurityMasterMapping.ToCreateCommand(create));
        result.IsSuccess.Should().BeTrue(string.Join(", ", result.ErrorDetails.Select(e => e.Message)));
        _original = SecurityMasterMapping.ToProjection(result.Snapshot!);
        _current = SecurityMasterMapping.ToDetail(_original);
        _query.GetByIdAsync(_id, Arg.Any<CancellationToken>()).Returns(_ => _current);
        _resolver.ResolveCanonicalAsync(Arg.Any<ResolveSecurityRequest>(), Arg.Any<CancellationToken>())
            .Returns(SecurityCanonicalResolution.Resolve(_id));
    }

    private TradingParametersBackfillService Service(string json = Overview, HttpStatusCode status = HttpStatusCode.OK,
        string? key = "synthetic", Action? onRequest = null)
    {
        var clients = Substitute.For<IHttpClientFactory>();
        clients.CreateClient(Meridian.Infrastructure.Http.HttpClientNames.Polygon).Returns(_ => new HttpClient(new StubHttpMessageHandler(message =>
        {
            _calls++;
            _url = message.RequestUri?.AbsoluteUri;
            _auth = message.Headers.Authorization?.ToString();
            onRequest?.Invoke();
            return new HttpResponseMessage(status) { Content = new StringContent(json) };
        })));
        return new(clients, _amender, _query, _resolver, NullLogger<TradingParametersBackfillService>.Instance, key);
    }

    private Task<TradingParametersBackfillResult> Run(TradingParametersBackfillService service)
        => service.BackfillTickerAsync("ABC.A", _id, "operator");

    private void NoWrites() => _ = _amender.DidNotReceiveWithAnyArgs().AmendTermsAsync(default!);

    [Fact]
    public async Task Overview_RoundTripsThroughDomainAndTradingReader_WithoutRestrictingOddLots()
    {
        using var service = Service();
        AmendSecurityTermsRequest? observed = null;
        _amender.AmendTermsAsync(Arg.Any<AmendSecurityTermsRequest>(), Arg.Any<CancellationToken>()).Returns(call =>
        {
            observed = call.Arg<AmendSecurityTermsRequest>();
            var result = SecurityMasterCommandFacade.Amend(SecurityMasterMapping.ToRecord(_original),
                SecurityMasterMapping.ToAmendCommand(observed, _original));
            return _current = SecurityMasterMapping.ToDetail(SecurityMasterMapping.ToProjection(result.Snapshot!));
        });

        var applied = await Run(service);
        applied.Outcome.Should().Be(Outcome.Applied);
        applied.Version.Should().Be(_original.Version + 1);
        applied.RoundLotSize.Should().Be(100);
        _auth.Should().Be("Bearer synthetic");
        _url.Should().Be("https://api.polygon.io/v3/reference/tickers/ABC.A");
        observed!.ExpectedVersion.Should().Be(_original.Version);
        observed.UpdatedBy.Should().Be("operator");
        observed.SourceRecordId.Should().Be("polygon:ABC.A");
        observed.AssetSpecificTermsPatch.Should().BeNull();
        foreach (var field in _original.CommonTerms.EnumerateObject().Where(p => p.Name != "roundLotSize"))
            JsonElement.DeepEquals(field.Value, _current.CommonTerms.GetProperty(field.Name)).Should().BeTrue(field.Name);

        var store = Substitute.For<ISecurityMasterStore>();
        store.GetDetailAsync(_id, Arg.Any<CancellationToken>()).Returns(_current);
        var events = Substitute.For<ISecurityMasterEventStore>();
        var reader = new SecurityMasterQueryService(events, store,
            new SecurityMasterAggregateRebuilder(events, Substitute.For<ISecurityMasterSnapshotStore>()));
        var parameters = await reader.GetCurrentTradingParametersAsync(_id);
        parameters!.RoundLotSize.Should().Be(100);
        parameters.LotSize.Should().Be(1);
        parameters.TickSize.Should().Be(0.01m);
        parameters.MinimumTradeIncrement.Should().BeNull();
        parameters.MinimumOrderSize.Should().BeNull();

        (await Run(service)).Outcome.Should().Be(Outcome.Unchanged);
        _ = _amender.ReceivedWithAnyArgs(1).AmendTermsAsync(default!);
    }

    [Theory]
    [InlineData("100", "0", Outcome.InvalidData)]
    [InlineData("100", "-1", Outcome.InvalidData)]
    [InlineData("100", "1.5", Outcome.InvalidData)]
    [InlineData("100", "\"100\"", Outcome.InvalidData)]
    [InlineData("100", "null", Outcome.Unsupported)]
    [InlineData("\"round_lot\"", "\"lot_size\"", Outcome.Unsupported)]
    [InlineData("\"round_lot\"", "\"min_tick_size\"", Outcome.Unsupported)]
    [InlineData("ABC.A", "OTHER", Outcome.Conflict)]
    [InlineData("BBG000ABC123", "BBG000DEF456", Outcome.Conflict)]
    [InlineData("XNAS", "XNYS", Outcome.Conflict)]
    [InlineData("usd", "eur", Outcome.Conflict)]
    [InlineData("stocks", "crypto", Outcome.Conflict)]
    [InlineData("true", "false", Outcome.Conflict)]
    [InlineData("OK", "ERROR", Outcome.InvalidData)]
    [InlineData("\"OK\"", "\"OK\",\"error\":\"restricted\"", Outcome.InvalidData)]
    [InlineData("\"OK\"", "\"OK\",\"errors\":[\"denied\"]", Outcome.InvalidData)]
    public async Task IneligibleEvidence_DoesNotAmend(string from, string to, Outcome expected)
    {
        using var service = Service(Overview.Replace(from, to, StringComparison.Ordinal));
        (await Run(service)).Outcome.Should().Be(expected);
        NoWrites();
    }

    [Theory]
    [InlineData("{")]
    [InlineData("{}")]
    [InlineData("""{"status":"OK","results":[]}""")]
    [InlineData("""{"status":"OK","results":{"ticker":"ABC","ticker":"ABC.A"}}""")]
    public async Task RejectsMalformedOverview(string body)
    {
        using var service = Service(body);
        (await Run(service)).Outcome.Should().Be(Outcome.InvalidData);
        NoWrites();
    }

    [Theory]
    [InlineData(HttpStatusCode.PartialContent)]
    [InlineData(HttpStatusCode.Accepted)]
    public async Task AnIncompleteLookupCannotSetTheRoundLot(HttpStatusCode status)
    {
        using var service = Service(status: status);
        (await Run(service)).Outcome.Should().Be(Outcome.Unavailable);
        NoWrites();
    }

    [Fact]
    public async Task ConflictingExistingRoundLot_IsNeverOverwritten()
    {
        _current = _current with { CommonTerms = JsonSerializer.SerializeToElement(new { displayName = "ABC", currency = "USD", roundLotSize = 50 }) };
        using var service = Service();
        (await Run(service)).Outcome.Should().Be(Outcome.Conflict);
        NoWrites();
    }

    [Fact]
    public async Task RejectsUnrelatedExpiredAndAmbiguousProviderTickersBeforeHttp()
    {
        using var service = Service();
        (await service.BackfillTickerAsync("OTHER", _id, "operator")).Outcome.Should().Be(Outcome.Unmatched);
        _current = _current with { Identifiers = [Ticker with { Provider = "other" }, Ticker with { ValidTo = Start.AddHours(1) }] };
        (await Run(service)).Outcome.Should().Be(Outcome.Unmatched);
        _current = _current with { Identifiers = [Ticker, Ticker with { Value = "SECOND" }] };
        (await Run(service)).Outcome.Should().Be(Outcome.Ambiguous);
        _current = _current with { Identifiers = [Ticker] };
        _resolver.ResolveCanonicalAsync(Arg.Any<ResolveSecurityRequest>(), Arg.Any<CancellationToken>())
            .Returns(new SecurityCanonicalResolution(SecurityResolutionStatus.Ambiguous, null, [_id, Guid.NewGuid()]));
        (await Run(service)).Outcome.Should().Be(Outcome.Ambiguous);
        _calls.Should().Be(0);
        NoWrites();
    }

    [Fact]
    public async Task MissingCredentialsOrDisabledMaster_NeverReportsSuccess()
    {
        using var service = Service(key: null);
        (await Run(service)).Outcome.Should().Be(Outcome.Unavailable);
        (await service.BackfillAllAsync("operator")).IncompleteReason.Should().NotBeNull();
        (await new NullTradingParametersBackfillService().BackfillAllAsync("operator")).IncompleteReason.Should().NotBeNull();
        _calls.Should().Be(0);
        NoWrites();
    }

    [Fact]
    public async Task CancellationDuringRequest_PropagatesWithoutWriting()
    {
        using var source = new CancellationTokenSource();
        using var service = Service(onRequest: source.Cancel);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => service.BackfillTickerAsync("ABC.A", _id, "operator", source.Token));
        NoWrites();
    }

    [Fact]
    public async Task StaleVersion_NeverRetriesAgainstNewerTerms()
    {
        using var service = Service();
        _amender.AmendTermsAsync(Arg.Any<AmendSecurityTermsRequest>(), Arg.Any<CancellationToken>())
            .ThrowsAsync(new SecurityMasterConcurrencyException(_id, 1, 2));
        (await Run(service)).Outcome.Should().Be(Outcome.Unverified);
        _ = _amender.ReceivedWithAnyArgs(1).AmendTermsAsync(default!);
    }

    [Fact]
    public async Task AmendmentRefusal_IsReported()
    {
        using var service = Service();
        _amender.AmendTermsAsync(Arg.Any<AmendSecurityTermsRequest>(), Arg.Any<CancellationToken>())
            .ThrowsAsync(new InvalidOperationException("refused"));
        (await Run(service)).Outcome.Should().Be(Outcome.Refused);
    }

    [Fact]
    public async Task CommitWithoutMatchingReadback_IsNeverCountedAsApplied()
    {
        using var service = Service();
        _amender.AmendTermsAsync(Arg.Any<AmendSecurityTermsRequest>(), Arg.Any<CancellationToken>())
            .Returns(_current with { Version = _current.Version + 1 });
        (await Run(service)).Outcome.Should().Be(Outcome.Unverified);
    }

    private SecuritySummaryDto Summary(Guid id, string assetClass) =>
        new(id, assetClass, SecurityStatusDto.Active, "ABC", "CODE", "USD", 1);

    [Fact]
    public async Task Bulk_PagesPastThousand_UsesProviderTickerAndCountsHttpFailure()
    {
        using var service = Service(status: HttpStatusCode.ServiceUnavailable);
        var first = Enumerable.Range(0, 1000).Select(_ => Summary(Guid.NewGuid(), "Bond")).ToArray();
        _query.SearchAsync(new SecuritySearchRequest("", 1000, 0, true), Arg.Any<CancellationToken>()).Returns(first);
        _query.SearchAsync(new SecuritySearchRequest("", 1000, 1000, true), Arg.Any<CancellationToken>())
            .Returns(new[] { Summary(_id, "Equity") });
        var report = await service.BackfillAllAsync("operator");
        report.Results.Should().HaveCount(1001);
        report.Results[^1].Ticker.Should().Be("ABC.A");
        report.Results[^1].Outcome.Should().Be(Outcome.Unavailable);
        report.Applied.Should().Be(0);
        report.Unsupported.Should().Be(1000);
        report.NeedsReview.Should().Be(1);
        _calls.Should().Be(1);
        NoWrites();
    }

    [Fact]
    public async Task DuplicateCandidate_RefusesUnstableEnumerationBeforeAnyWrites()
    {
        using var service = Service();
        var item = Summary(_id, "Equity");
        _query.SearchAsync(Arg.Any<SecuritySearchRequest>(), Arg.Any<CancellationToken>()).Returns(new[] { item, item });
        (await service.BackfillAllAsync("operator")).IncompleteReason.Should().NotBeNull();
        _calls.Should().Be(0);
        NoWrites();
    }
}
