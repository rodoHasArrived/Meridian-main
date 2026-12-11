using System.Text.Json.Nodes;
using FluentAssertions;
using Meridian.Contracts.Domain.Enums;
using Meridian.Infrastructure.Adapters.Alpaca;
using Meridian.Infrastructure.Adapters.Core;
using NSubstitute;
using Xunit;

namespace Meridian.Tests.Infrastructure.Providers.Simulation;

/// <summary>
/// Synthetic wire evidence for the two API origins used by the real options adapter. The
/// documented contracts endpoint returns string strikes and size; snapshots quote premium per
/// share. Source: docs.alpaca.markets/reference/get-options-contracts and /reference/optionchain.
/// This class does not certify live entitlement or the unmerged #4105 contract-admission changes.
/// </summary>
[Trait("Category", "Unit")]
public sealed class AlpacaOptionsSimulationTests
{
    private const string Underlying = "ZZSYN1";
    private const string Ticker = "ZZSYN1261120C00100000";
    private static readonly DateOnly Expiration = new(2026, 11, 20);
    internal static readonly DateTimeOffset SimulationClock = new(2026, 11, 5, 15, 31, 0, TimeSpan.Zero);
    private const string ContractPath = "/v2/options/contracts";
    private const string SnapshotPath = "/v1beta1/options/snapshots/ZZSYN1";
    private const string ContractBody = """
        {"option_contracts":[{"id":"synthetic-option-contract","symbol":"ZZSYN1261120C00100000",
        "underlying_symbol":"ZZSYN1","expiration_date":"2026-11-20","strike_price":"100",
        "type":"call","style":"american","size":"100","status":"active",
        "open_interest":"42","open_interest_date":"2026-11-04"}],"next_page_token":null}
        """;
    private const string SnapshotBody = """
        {"snapshots":{"ZZSYN1261120C00100000":{
        "latestQuote":{"bp":4.00,"bs":2,"ap":4.50,"as":3,"t":"2026-11-05T15:30:00Z"},
        "latestTrade":{"p":4.25,"s":3,"t":"2026-11-05T15:29:00Z"},
        "greeks":{"delta":0.5,"gamma":0.02,"theta":-0.01,"vega":0.1},
        "impliedVolatility":0.25,"dailyBar":{"v":170}}},"next_page_token":null}
        """;

    [Fact]
    public async Task WireMock_ContractDiscovery_StringStrikesAndPagesKeepRequestedExpiration()
    {
        var first = JsonNode.Parse(ContractBody)!;
        first["next_page_token"] = "synthetic-next";
        var second = JsonNode.Parse(ContractBody)!;
        second["option_contracts"]![0]!["symbol"] = "ZZSYN1261120C00105000";
        second["option_contracts"]![0]!["strike_price"] = "105";
        using var sim = new ProviderSimulation(new("alpaca-option-contract-discovery", 1, "paper-api.alpaca.markets", [
            ContractStep(first.ToJsonString()), ContractStep(second.ToJsonString(), "synthetic-next")
        ], ClockUtc: SimulationClock));
        using var client = sim.CreateClient();
        var provider = Create(client);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(20));

        var strikes = await provider.GetStrikesAsync(Underlying, Expiration, deadline.Token);

        strikes.Should().Equal(100m, 105m);
        OfflineProviderCertification.Check(sim.ScenarioId, sim, true).Outcome.Should().Be(CertificationOutcome.Passed);
    }

    [Fact]
    public async Task WireMock_StandardOption_MapsContractPriceAndUnitsAcrossBothApis()
    {
        using var data = DataSimulation("alpaca-option-standard-data", SnapshotBody);
        using var trading = TradingSimulation("alpaca-option-standard-contract", ContractBody);
        using var routing = new OriginRoutingHandler(data, trading);
        using var client = new HttpClient(routing, disposeHandler: false);
        var provider = Create(client);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(20));

        var chain = await provider.GetChainSnapshotAsync(Underlying, Expiration, ct: deadline.Token);

        chain.Should().NotBeNull();
        chain!.UnderlyingSymbol.Should().Be(Underlying);
        chain.UnderlyingPrice.Should().Be(100m);
        chain.Puts.Should().BeEmpty();
        var call = chain.Calls.Should().ContainSingle().Subject;
        call.Contract.OccSymbol.Should().Be(Ticker);
        call.Contract.Strike.Should().Be(100m);
        call.Contract.Expiration.Should().Be(Expiration);
        call.Contract.Right.Should().Be(OptionRight.Call);
        call.Contract.Style.Should().Be(OptionStyle.American);
        call.Contract.Multiplier.Should().Be(100);
        call.Contract.Currency.Should().Be("USD");
        call.BidPrice.Should().Be(4m);
        call.AskPrice.Should().Be(4.5m);
        call.LastPrice.Should().Be(4.25m);
        call.OpenInterest.Should().Be(42);
        call.Volume.Should().Be(170, "session volume must not become the size of the last trade");
        (call.BidPrice * call.Contract.Multiplier).Should().Be(400m,
            "one synthetic standard contract at USD4 per share represents USD400 premium");
        OfflineProviderCertification.CheckGroup("alpaca-option-standard", [data, trading], true)
            .Outcome.Should().Be(CertificationOutcome.Passed);
    }

    // Admission probes report current adapter defects as Failed/Incomplete. They intentionally do
    // not assert that #4105 behavior already exists or encode a deficient default as a passing test.
    internal static async Task<CertificationEvidence> ContractTermsAdmissionProbe(
        string name, string defect, CancellationToken ct, string? unmatchedOrigin = null)
    {
        var listing = JsonNode.Parse(ContractBody)!;
        var contract = listing["option_contracts"]![0]!.AsObject();
        var snapshots = SnapshotBody;
        switch (defect)
        {
            case "adjusted-multiplier":
                contract["size"] = "50";
                break;
            case "missing-multiplier":
                contract.Remove("size");
                break;
            case "missing-style":
                contract.Remove("style");
                break;
            case "wrong-native-expiration":
                snapshots = snapshots.Replace(Ticker, "ZZSYN1261127C00100000", StringComparison.Ordinal);
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(defect));
        }
        using var data = DataSimulation(name + "-data", snapshots, unmatchedOrigin == "data");
        using var trading = TradingSimulation(name + "-contract", listing.ToJsonString(), unmatchedOrigin == "trading");
        using var routing = new OriginRoutingHandler(data, trading);
        using var client = new HttpClient(routing, disposeHandler: false);
        var provider = Create(client);
        try
        {
            var chain = await provider.GetChainSnapshotAsync(Underlying, Expiration, ct: ct);
            if (chain is null)
                return ContractProbeEvidence(name, [data, trading], CertificationOutcome.Incomplete,
                    "no-explicit-contract-admission");
            var preservesReportedMultiplier = defect == "adjusted-multiplier"
                && chain.Calls.Count == 1 && chain.Calls[0].Contract.Multiplier == 50;
            return ContractProbeEvidence(name, [data, trading],
                preservesReportedMultiplier ? CertificationOutcome.Passed : CertificationOutcome.Failed,
                preservesReportedMultiplier ? "reported-multiplier-preserved" : "contract-terms-admitted-incorrectly");
        }
        catch (OptionsDataUnavailableException)
        {
            return ContractProbeEvidence(name, [data, trading], CertificationOutcome.Passed, "contract-terms-rejected");
        }
        catch (Exception) when (!ct.IsCancellationRequested)
        {
            return ContractProbeEvidence(name, [data, trading], CertificationOutcome.InfrastructureFailure,
                "negative-control-execution-error");
        }
    }

    private static CertificationEvidence ContractProbeEvidence(string name, IReadOnlyList<ProviderSimulation> simulations,
        CertificationOutcome outcome, string code)
    {
        if (simulations.Any(simulation => !simulation.Complete))
        {
            outcome = outcome == CertificationOutcome.InfrastructureFailure ? outcome : CertificationOutcome.Incomplete;
            code = "negative-control-transcript-incomplete";
        }
        var references = simulations.Select(simulation => new CertificationScenarioReference(simulation.Scenario.Id,
            simulation.Scenario.Version, simulation.ScenarioDigest, simulation.Scenario.Seed, simulation.Scenario.EffectiveClock))
            .OrderBy(reference => reference.Id, StringComparer.Ordinal).ToArray();
        return new(name, outcome, code, CertificationReportStore.ScenarioGroupDigest(references), Scenarios: references);
    }

    [Theory]
    [InlineData("data")]
    [InlineData("trading")]
    public async Task OptionNegativeControl_UnmatchedOriginCannotCountAsDetectedFinancialDefect(string origin)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var evidence = await ContractTermsAdmissionProbe("alpaca-control-incomplete-" + origin,
            "adjusted-multiplier", deadline.Token, unmatchedOrigin: origin);

        evidence.Outcome.Should().BeOneOf(CertificationOutcome.Incomplete, CertificationOutcome.InfrastructureFailure);
        evidence.Code.Should().Be("negative-control-transcript-incomplete");
        evidence.Scenarios.Should().HaveCount(2);
        CertificationReportStore.ScenarioGroupDigest(evidence.Scenarios!).Should().Be(evidence.ScenarioDigest);
    }

    private static AlpacaOptionsChainProvider Create(HttpClient client) => new(
        Substitute.For<IHttpClientFactory>(), "synthetic-option-key", "synthetic-option-secret",
        httpClient: client, useSandbox: true);

    private static Dictionary<string, string> Authentication() => new()
    {
        ["APCA-API-KEY-ID"] = "synthetic-option-key",
        ["APCA-API-SECRET-KEY"] = "synthetic-option-secret"
    };

    private static SimulationStep ContractStep(string body, string? token = null)
    {
        var query = new Dictionary<string, string>
        {
            ["underlying_symbols"] = Underlying,
            ["expiration_date"] = "2026-11-20",
            ["status"] = "active",
            ["limit"] = "10000"
        };
        if (token is not null)
            query["page_token"] = token;
        return new("GET", ContractPath, 200, body, Query: query, Headers: Authentication());
    }

    private static ProviderSimulation TradingSimulation(string id, string body, bool mismatchTranscript = false) => new(new(
        id, 1, "paper-api.alpaca.markets", [ContractStep(body) with
        {
            HeaderName = mismatchTranscript ? "X-Synthetic-Required-Transcript" : null,
            HeaderValue = mismatchTranscript ? "unfulfilled" : null
        }], ClockUtc: SimulationClock));

    private static ProviderSimulation DataSimulation(string id, string body, bool mismatchTranscript = false) => new(new(id, 1, "data.alpaca.markets", [
        new("GET", "/v2/stocks/ZZSYN1/trades/latest", 200,
            """{"symbol":"ZZSYN1","trade":{"p":100,"s":10,"t":"2026-11-05T15:30:00Z"}}""", Headers: Authentication(),
            HeaderName: mismatchTranscript ? "X-Synthetic-Required-Transcript" : null,
            HeaderValue: mismatchTranscript ? "unfulfilled" : null),
        new("GET", SnapshotPath, 200, body, Query: new Dictionary<string, string>
        { ["expiration_date"] = "2026-11-20", ["feed"] = "indicative", ["limit"] = "1000" }, Headers: Authentication())
    ], ClockUtc: SimulationClock));

    private sealed class OriginRoutingHandler(ProviderSimulation data, ProviderSimulation trading) : HttpMessageHandler
    {
        private readonly HttpMessageInvoker _data = new(data.CreateHandler());
        private readonly HttpMessageInvoker _trading = new(trading.CreateHandler());

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) =>
            request.RequestUri?.Host switch
            {
                "data.alpaca.markets" => _data.SendAsync(request, ct),
                "paper-api.alpaca.markets" => _trading.SendAsync(request, ct),
                _ => throw new InvalidOperationException("The options scenario does not permit this origin.")
            };

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            { _data.Dispose(); _trading.Dispose(); }
            base.Dispose(disposing);
        }
    }
}
