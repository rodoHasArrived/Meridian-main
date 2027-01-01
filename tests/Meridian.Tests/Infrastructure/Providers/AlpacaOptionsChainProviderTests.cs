using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using FluentAssertions;
using Meridian.Contracts.Domain.Enums;
using Meridian.Contracts.Domain.Models;
using Meridian.Contracts.SecurityMaster;
using Meridian.Core.Config;
using Meridian.Infrastructure.Adapters.Alpaca;
using Meridian.Infrastructure.Adapters.Core;
using NSubstitute;

namespace Meridian.Tests.Infrastructure.Providers;

/// <summary>
/// Synthetic Trading API metadata and Market Data API observations protect native identity,
/// contractual economics, complete acquisition and independent source times. Fixtures follow
/// Alpaca's documented wire shapes; these tests make no live requests or entitlement claims.
/// </summary>
[Trait("Category", "Unit")]
public sealed partial class AlpacaOptionsChainProviderTests : IDisposable
{
    private const string KeyId = "synthetic-alpaca-key";
    private const string SecretKey = "synthetic-alpaca-secret";
    private const string UnderlyingId = "b0b6dd9d-8b9b-48a9-ba46-b9d54906e415";
    private const string ContractPath = "/v2/options/contracts";
    private const string AssetPath = "/v2/assets/ACME";
    private const string SnapshotPath = "/v1beta1/options/snapshots/ACME";
    private const string SingleSnapshotPath = "/v1beta1/options/snapshots";
    private const string UnderlyingPath = "/v2/stocks/ACME/trades/latest";
    private const string QuoteTime = "2026-12-10T15:30:00.123456789Z";
    private const string TradeTime = "2026-12-10T15:29:00.987654321Z";
    private const string UnderlyingTime = "2026-12-10T15:29:30.204736504Z";
    private const long QuoteNanoseconds = 1796916600123456789;
    private const long TradeNanoseconds = 1796916540987654321;
    private const long UnderlyingNanoseconds = 1796916570204736504;
    private static readonly DateOnly Expiry = new(2026, 12, 18);
    private static readonly DateTimeOffset ReceiptTime = new(2026, 12, 10, 15, 31, 0, TimeSpan.Zero);
    private readonly List<RateLimiter> _limiters = [];

    public void Dispose()
    {
        foreach (var limiter in _limiters)
            limiter.Dispose();
    }

    private static CancellationTokenSource Deadline() => new(TimeSpan.FromSeconds(10));

    private static string Ticker(decimal strike = 100m, string right = "C", string root = "ACME", DateOnly? expiry = null)
        => $"{root}{(expiry ?? Expiry).ToString("yyMMdd", CultureInfo.InvariantCulture)}{right}" +
           (strike * 1000m).ToString("00000000", CultureInfo.InvariantCulture);

    private static JsonObject Contract(decimal strike = 100m, string right = "C", DateOnly? expiry = null)
        => new()
        {
            ["id"] = $"{(expiry ?? Expiry):yyyyMMdd}-0000-0000-{(right == "C" ? "0001" : "0002")}-{strike * 1000m:000000000000}",
            ["symbol"] = Ticker(strike, right, expiry: expiry),
            ["name"] = "Synthetic ACME option",
            ["status"] = "active",
            ["tradable"] = true,
            ["expiration_date"] = (expiry ?? Expiry).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            ["root_symbol"] = "ACME",
            ["underlying_symbol"] = "ACME",
            ["underlying_asset_id"] = UnderlyingId,
            ["type"] = right == "C" ? "call" : "put",
            ["style"] = "american",
            ["strike_price"] = strike.ToString(CultureInfo.InvariantCulture),
            ["multiplier"] = "100",
            ["size"] = "100",
            ["deliverables"] = new JsonArray(Deliverable()),
            ["open_interest"] = "237",
            ["open_interest_date"] = "2026-12-09",
            ["ppind"] = true
        };

    private static JsonObject Deliverable()
        => new()
        {
            ["type"] = "equity",
            ["symbol"] = "ACME",
            ["asset_id"] = UnderlyingId,
            ["amount"] = "100",
            ["allocation_percentage"] = "100",
            ["settlement_method"] = "CCC",
            ["settlement_type"] = "T+1",
            ["delayed_settlement"] = false
        };

    private static JsonObject Asset()
        => new()
        {
            ["id"] = UnderlyingId,
            ["symbol"] = "ACME",
            ["class"] = "us_equity",
            ["exchange"] = "NASDAQ",
            ["status"] = "active",
            ["tradable"] = true
        };

    private static JsonObject Underlying()
        => new()
        {
            ["symbol"] = "ACME",
            ["trade"] = new JsonObject
            {
                ["p"] = 101m,
                ["s"] = 80,
                ["t"] = UnderlyingTime,
                ["x"] = "V",
                ["i"] = 123,
                ["c"] = new JsonArray("@"),
                ["z"] = "C"
            }
        };

    private static JsonObject Snapshot()
        => new()
        {
            ["latestQuote"] = new JsonObject
            {
                ["bp"] = 4.90m,
                ["bs"] = 10,
                ["bx"] = "C",
                ["ap"] = 5.10m,
                ["as"] = 20,
                ["ax"] = "B",
                ["c"] = "A",
                ["t"] = QuoteTime
            },
            ["latestTrade"] = new JsonObject
            {
                ["p"] = 4.95m,
                ["s"] = 2,
                ["t"] = TradeTime,
                ["x"] = "A",
                ["c"] = "I"
            },
            ["greeks"] = new JsonObject
            {
                ["delta"] = 0.55m,
                ["gamma"] = 0.02m,
                ["theta"] = -0.03m,
                ["vega"] = 0.12m,
                ["rho"] = 0.01m
            },
            ["impliedVolatility"] = 0.25m
        };

    private static string Contracts(IEnumerable<JsonObject> rows, string? next = null)
        => new JsonObject
        {
            ["option_contracts"] = new JsonArray(rows.Select(row => row.DeepClone()).ToArray()),
            ["next_page_token"] = next
        }.ToJsonString();

    private static string Snapshots(IEnumerable<(string Symbol, JsonObject Value)> rows, string? next = null)
    {
        var snapshots = new JsonObject();
        foreach (var (symbol, value) in rows)
            snapshots.Add(symbol, value.DeepClone());
        return new JsonObject { ["snapshots"] = snapshots, ["next_page_token"] = next }.ToJsonString();
    }

    private static HttpResponseMessage Json(string body, HttpStatusCode status = HttpStatusCode.OK)
        => new(status) { Content = new TrackingContent(body) };

    private static HttpResponseMessage DefaultResponse(HttpRequestMessage request,
        JsonObject? contract = null, JsonObject? snapshot = null, JsonObject? asset = null, JsonObject? underlying = null)
    {
        contract ??= Contract();
        return request.RequestUri!.AbsolutePath switch
        {
            ContractPath => Json(Contracts([contract])),
            AssetPath => Json((asset ?? Asset()).ToJsonString()),
            UnderlyingPath => Json((underlying ?? Underlying()).ToJsonString()),
            SnapshotPath or SingleSnapshotPath => Json(Snapshots([(contract["symbol"]!.GetValue<string>(), snapshot ?? Snapshot())])),
            var path when path.StartsWith(ContractPath + "/", StringComparison.Ordinal) => Json(contract.ToJsonString()),
            _ => throw new InvalidOperationException("Unexpected synthetic route: " + request.RequestUri.AbsolutePath)
        };
    }

    private static Handler Market(JsonObject? contract = null, JsonObject? snapshot = null,
        JsonObject? asset = null, JsonObject? underlying = null)
        => new((request, _) => DefaultResponse(request, contract, snapshot, asset, underlying));

    private AlpacaOptionsChainProvider Create(HttpClient http, bool sandbox = true,
        string? feed = "indicative", string underlyingFeed = "iex", ISecurityMasterQueryService? securityMaster = null,
        TimeProvider? timeProvider = null)
    {
        var limiter = new RateLimiter(100000, TimeSpan.FromMinutes(1), TimeSpan.Zero);
        _limiters.Add(limiter);
        return new AlpacaOptionsChainProvider(Substitute.For<IHttpClientFactory>(), KeyId, SecretKey, http,
            useSandbox: sandbox, options: new AlpacaOptions(OptionsFeed: feed, OptionsUnderlyingFeed: underlyingFeed),
            securityMaster: securityMaster, timeProvider: timeProvider ?? new FixedClock(), rateLimiter: limiter);
    }

    private static OptionContractSpec RequestedContract() => new("ACME", 100m, Expiry,
        OptionRight.Call, OccSymbol: Ticker());

    private static async Task<object?> FetchAsync(AlpacaOptionsChainProvider provider, string kind, CancellationToken ct)
        => kind switch
        {
            "expirations" => await provider.GetExpirationsAsync("ACME", ct),
            "strikes" => await provider.GetStrikesAsync("ACME", Expiry, ct),
            "chain" => await provider.GetChainSnapshotAsync("ACME", Expiry, ct: ct),
            "quote" => await provider.GetOptionQuoteAsync(RequestedContract(), ct),
            _ => throw new ArgumentOutOfRangeException(nameof(kind))
        };

    private static DateTimeOffset SourceTime(long nanoseconds) => DateTimeOffset.UnixEpoch.AddTicks(nanoseconds / 100);

    private sealed class FixedClock : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => ReceiptTime;
    }

    private sealed class TrackingContent(string body) : StringContent(body, Encoding.UTF8, "application/json")
    {
        public bool IsDisposed { get; private set; }
        public Action? OnDispose { get; init; }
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
        public Handler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> respond) => _respond = respond;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            Requests.Add(request.RequestUri!);
            var response = await _respond(request, ct);
            if (response.Content is TrackingContent content)
                Contents.Add(content);
            return response;
        }
    }
}
