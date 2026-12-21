using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using System.Web;
using FluentAssertions;
using Meridian.Contracts.Domain.Enums;
using Meridian.Contracts.Domain.Models;
using Meridian.Infrastructure.Adapters.Core;
using Meridian.Infrastructure.Adapters.Polygon;
using NSubstitute;
using Xunit;

namespace Meridian.Tests.Infrastructure.Providers;

/// <summary>
/// Synthetic option-listing and market-observation fixtures guard against truncated chains,
/// invented economic terms, missing-price fabrication and delayed-feed relabelling. Payloads
/// follow the Polygon/Massive reference-contract and option-snapshot REST schemas; no live
/// requests or provider credentials are used.
/// </summary>
[Trait("Category", "Unit")]
public sealed partial class PolygonOptionsChainProviderTests
{
    private const string ApiKey = "synthetic+polygon&options-key-0001";
    private const string ReferencePath = "/v3/reference/options/contracts";
    private const string SnapshotPath = "/v3/snapshot/options/ACME";
    private const long QuoteNanoseconds = 1796830200123456789;
    private const long UnderlyingNanoseconds = 1796829300000000000;
    private const long TradeNanoseconds = 1796830198000000000;
    private static readonly DateOnly Expiry = new(2026, 12, 18);
    private static readonly DateTimeOffset ReceiptTime = new(2026, 12, 9, 15, 31, 0, TimeSpan.Zero);

    private static CancellationTokenSource Deadline() => new(TimeSpan.FromSeconds(10));

    private static string Ticker(decimal strike = 100m, string right = "C", string root = "ACME", DateOnly? expiry = null)
        => $"O:{root}{(expiry ?? Expiry).ToString("yyMMdd", CultureInfo.InvariantCulture)}{right}" +
           (strike * 1000m).ToString("00000000", CultureInfo.InvariantCulture);

    private static JsonObject Reference(decimal strike = 100m, string right = "C", DateOnly? expiry = null)
        => new()
        {
            ["ticker"] = Ticker(strike, right, expiry: expiry),
            ["underlying_ticker"] = "ACME",
            ["expiration_date"] = (expiry ?? Expiry).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            ["strike_price"] = strike,
            ["contract_type"] = right == "C" ? "call" : "put",
            ["exercise_style"] = "american",
            ["shares_per_contract"] = 100,
            ["type"] = "standard",
            ["underlying_type"] = "equity"
        };

    private static JsonObject Snapshot(decimal strike = 100m, string right = "C")
    {
        var reference = Reference(strike, right);
        var details = new JsonObject();
        foreach (var field in new[] { "ticker", "expiration_date", "strike_price", "contract_type", "exercise_style", "shares_per_contract" })
            details[field] = reference[field]!.DeepClone();

        // A synthetic ACME share at 101, a 100-strike option quoted 4.90/5.10, and a
        // separately timestamped underlying feed are deliberately independent observations.
        return new JsonObject
        {
            ["details"] = details,
            ["last_quote"] = new JsonObject
            {
                ["bid"] = 4.90m,
                ["ask"] = 5.10m,
                ["bid_size"] = 10,
                ["ask_size"] = 20,
                ["last_updated"] = QuoteNanoseconds,
                ["timeframe"] = "REAL-TIME"
            },
            ["underlying_asset"] = new JsonObject
            {
                ["ticker"] = "ACME",
                ["price"] = 101m,
                ["last_updated"] = UnderlyingNanoseconds,
                ["timeframe"] = "DELAYED"
            },
            ["last_trade"] = new JsonObject
            {
                ["price"] = 4.95m,
                ["size"] = 2,
                ["sip_timestamp"] = TradeNanoseconds,
                ["timeframe"] = "REAL-TIME"
            },
            ["day"] = new JsonObject
            {
                ["close"] = 4.75m,
                ["volume"] = 0,
                ["last_updated"] = TradeNanoseconds
            }
        };
    }

    private static string Page(IEnumerable<JsonObject> rows, string? next = null, string status = "OK")
        => new JsonObject
        {
            ["status"] = status,
            ["results"] = new JsonArray(rows.Select(row => (JsonNode)row.DeepClone()).ToArray()),
            ["next_url"] = next
        }.ToJsonString();

    private static string Single(JsonObject row)
        => new JsonObject { ["status"] = "OK", ["results"] = row.DeepClone() }.ToJsonString();

    private static HttpResponseMessage Json(string body, HttpStatusCode status = HttpStatusCode.OK)
        => new(status) { Content = new TrackingContent(body) };

    private static Handler Market(JsonObject reference, JsonObject snapshot, bool single = false)
        => new((request, _) =>
        {
            var path = request.RequestUri!.AbsolutePath;
            return Json(path == ReferencePath
                ? Page([reference])
                : single && path.StartsWith(ReferencePath + "/", StringComparison.Ordinal)
                    ? Single(reference)
                    : single ? Single(snapshot) : Page([snapshot]));
        });

    private static PolygonOptionsChainProvider Create(HttpClient http)
        => new(Substitute.For<IHttpClientFactory>(), apiKey: ApiKey, httpClient: http,
            timeProvider: new FixedClock());

    private static DateTimeOffset SourceTime(long nanoseconds)
        => DateTimeOffset.UnixEpoch.AddTicks(nanoseconds / 100);

    private static async Task<object?> FetchAsync(PolygonOptionsChainProvider provider, string kind, CancellationToken ct)
        => kind switch
        {
            "expirations" => await provider.GetExpirationsAsync("ACME", ct),
            "strikes" => await provider.GetStrikesAsync("ACME", Expiry, ct),
            "chain" => await provider.GetChainSnapshotAsync("ACME", Expiry, ct: ct),
            "quote" => await provider.GetOptionQuoteAsync(new OptionContractSpec("ACME", 100m, Expiry,
                OptionRight.Call, OccSymbol: Ticker()), ct),
            _ => throw new ArgumentOutOfRangeException(nameof(kind))
        };

    private static List<Uri> PageRequests(Handler handler, string kind)
        => handler.Requests.Where(uri => uri.AbsolutePath == (kind == "chain" ? SnapshotPath : ReferencePath)).ToList();

    private sealed class FixedClock : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => ReceiptTime;
    }

    private sealed class TrackingContent(string value) : StringContent(value, Encoding.UTF8, "application/json")
    {
        public bool IsDisposed { get; private set; }
        public Action? OnDispose { get; set; }
        protected override void Dispose(bool disposing)
        {
            var firstDispose = !IsDisposed;
            IsDisposed = true;
            if (firstDispose)
                OnDispose?.Invoke();
            base.Dispose(disposing);
        }
    }

    private sealed class Handler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> _respond;
        public List<Uri> Requests { get; } = [];
        public List<TrackingContent> Contents { get; } = [];

        public Handler(Func<HttpRequestMessage, CancellationToken, HttpResponseMessage> respond)
            : this((request, ct) => Task.FromResult(respond(request, ct))) { }

        public Handler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> respond)
            => _respond = respond;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Requests.Add(request.RequestUri!);
            var response = await _respond(request, cancellationToken);
            if (response.Content is TrackingContent content)
                Contents.Add(content);
            return response;
        }
    }

    [Theory]
    [InlineData(true, "C")]
    [InlineData(false, "C")]
    [InlineData(true, "P")]
    [InlineData(false, "P")]
    public async Task BinaryResearch_FixedCashAndKpiScale_NeverEnterStandardOptionChain(bool kpi, string right)
    {
        var row = Reference(right: right);
        var ticker = Ticker(right: right, root: kpi ? "KACME" : "B1CME");
        row["ticker"] = ticker;
        row["type"] = "binary";
        row["underlying_type"] = kpi ? "kpi" : "equity";
        row["underlying_ticker"] = kpi ? "KACME" : "ACME";
        row["exercise_style"] = "european";
        row["primary_exchange"] = kpi ? "XCBO" : "XASE";
        row["shares_per_contract"] = kpi ? 1 : 100;
        row["additional_underlyings"] = new JsonArray(new JsonObject
        { ["type"] = "currency", ["underlying"] = "USD", ["amount"] = kpi ? 1 : 100 });
        if (kpi)
        {
            row["company_ticker"] = "ACME";
            row["metric"] = "Revenue ($b)";
            row["reporting_period"] = "2026Q4";
            row["report_time"] = "PM";
            row["scale"] = 1_000_000_000;
        }
        using var handler = Market(row, Snapshot(), single: true);
        using var http = new HttpClient(handler);
        var provider = Create(http);
        var contract = await provider.GetBinaryResearchContractAsync(ticker);
        contract.Threshold.Should().Be(kpi ? 100_000_000_000m : 100m);
        contract.PremiumUsd(0.40m).Should().Be(kpi ? 0.40m : 40m);
        var expiry = new DateTimeOffset(2026, 12, 18, 22, 0, 0, TimeSpan.Zero);
        var direction = right == "C" ? 1m : -1m;
        var evidence = new BinarySettlementEvidence(ticker, "ACME", kpi ? "Revenue ($b)" : null,
            kpi ? "2026Q4" : null, Expiry, contract.Threshold + direction, expiry, new string('a', 64),
            kpi ? null : expiry.AddHours(-1));
        contract.IndicativePayoutUsd(evidence, expiry).Should().Be(kpi ? 1m : 100m);
        contract.IndicativePayoutUsd(evidence with { ReportedValue = contract.Threshold - direction }, expiry).Should().Be(0m);
        contract.IndicativePayoutUsd(evidence with { ReportedValue = contract.Threshold }, expiry).Should().BeNull();
        contract.IndicativePayoutUsd(evidence, expiry.AddSeconds(-1)).Should().BeNull();
        contract.IndicativePayoutUsd(evidence with { Metric = "wrong" }, expiry).Should().BeNull();
        contract.IndicativePayoutUsd(evidence with { DocumentHash = "invalid" }, expiry).Should().BeNull();
        contract.IndicativePayoutUsd(evidence with { OfficialEquityCloseAt = expiry.AddMinutes(1) }, expiry).Should().BeNull();
        if (!kpi)
        {
            contract.IndicativePayoutUsd(evidence with { OfficialEquityCloseAt = null }, expiry).Should().BeNull();
            contract.IndicativePayoutUsd(evidence with { OfficialEquityCloseAt = expiry.AddDays(-1) }, expiry).Should().BeNull();
            contract.IndicativePayoutUsd(evidence with { AvailableAt = expiry.AddHours(-2) }, expiry).Should().BeNull();
        }
        var early = evidence with { AvailableAt = expiry.AddDays(-1) };
        contract.IndicativePayoutUsd(early, expiry.AddDays(-1)).Should().BeNull();
        if (kpi)
            contract.IndicativePayoutUsd(early, expiry).Should().Be(1m);
        else
            contract.IndicativePayoutUsd(early, expiry).Should().BeNull();
        var standard = () => provider.GetExpirationsAsync("ACME");
        await standard.Should().ThrowAsync<OptionsDataUnavailableException>();

        var invalid = () => provider.GetBinaryResearchContractAsync(ticker);
        if (kpi)
        {
            row["underlying_ticker"] = "KOTHER";
            await invalid.Should().ThrowAsync<OptionsDataUnavailableException>();
            row["underlying_ticker"] = "KACME";
        }
        row["additional_underlyings"] = null;
        await invalid.Should().ThrowAsync<OptionsDataUnavailableException>();
    }
}
