using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using FluentAssertions;
using Meridian.Execution.Sdk;
using Meridian.Infrastructure.Adapters.Core;
using Meridian.Infrastructure.Adapters.InteractiveBrokers;
using Meridian.Infrastructure.Adapters.Schwab;
using Meridian.Infrastructure.Adapters.SnapTrade;
using Meridian.Tests.Infrastructure.Providers.Conformance;
using Meridian.Tests.TestHelpers;
using static Meridian.Tests.Infrastructure.Providers.Brokerage.BrokerageSnapshotSamples;

namespace Meridian.Tests.Infrastructure.Providers.Brokerage;

[Trait("Category", "Unit")]
public sealed class BrokerageSnapshotReaderTests
{
    [Fact]
    public async Task SnapTrade_ReadsOnlyInvestmentAccountsAndPreservesTheOlderObservationAndFieldGaps()
    {
        using var reader = new SnapTradeSnapshotReader(Client("https://api.snaptrade.com/", Token,
            ("accounts/all", SnapAccounts),
            ($"accounts/{SnapAccount}/balances/v2", SnapBalance),
            ($"accounts/{SnapAccount}/positions/all", SnapPositions)), SnapAccount, Token);

        var snapshot = await reader.GetPortfolioSnapshotAsync(SnapAccount);

        new BrokerageAccountSyncConformance("snaptrade", SnapAccount).PartialComparison(snapshot, 0m, 13.001m, null, "CAD");
        snapshot.ComparisonOnly.Should().BeTrue();
        snapshot.RetrievedAt.Should().Be(new DateTimeOffset(2026, 6, 5, 18, 35, 0, TimeSpan.Zero));
        var holding = snapshot.Positions.Single();
        holding.Quantity.Should().Be(0.12345678901234567m);
        holding.ReportedMarketPrice.Should().Be(10.5m);
        holding.ReportedAverageEntryPrice.Should().BeNull();
        holding.ReportedMarketValue.Should().BeNull();
        holding.ReportedUnrealizedPnl.Should().BeNull();
        snapshot.AccountSnapshot.Should().BeNull();
    }

    [Theory]
    [InlineData("wrong-account")]
    [InlineData("duplicate")]
    [InlineData("unreported-paper-status")]
    [InlineData("currency")]
    [InlineData("unknown-currency")]
    [InlineData("underflow")]
    [InlineData("quoted-underflow")]
    [InlineData("loss-of-precision")]
    [InlineData("grouping")]
    [InlineData("trailing-sign")]
    [InlineData("nonzero-grant")]
    [InlineData("mixed-cash")]
    [InlineData("unmapped-instrument")]
    [InlineData("ambiguous-time")]
    [InlineData("no-positions")]
    [InlineData("malformed-number")]
    [InlineData("missing-quantity")]
    [InlineData("future-clock")]
    [InlineData("duplicate-key")]
    public async Task SnapTrade_RefusesAmbiguousOrPartialResponses(string failure)
    {
        static string WithDuplicateAccount(string json)
        {
            var payload = JsonNode.Parse(json)!;
            var rows = payload["results"]!.AsArray();
            rows.Add(rows[0]!.DeepClone());
            return payload.ToJsonString();
        }

        var accounts = failure switch
        {
            "unknown-currency" => SnapAccounts.Replace("CAD", "ZZZ"),
            "wrong-account" => SnapAccounts.Replace(SnapAccount, Guid.NewGuid().ToString()),
            "duplicate" => WithDuplicateAccount(SnapAccounts),
            "unreported-paper-status" => SnapAccounts.Replace("false", "null"),
            _ => SnapAccounts
        };
        var balance = failure switch
        {
            "underflow" => SnapBalance.Replace("\"0.00\"", "1e-29"),
            "quoted-underflow" => SnapBalance.Replace("0.00", "0.00000000000000000000000000001"),
            "loss-of-precision" => SnapBalance.Replace("13.001", "13.00100000000000000000000000011"),
            "grouping" => SnapBalance.Replace("13.001", "1,3.001"),
            "trailing-sign" => SnapBalance.Replace("13.001", "13.001-"),
            "currency" => SnapBalance.Replace("CAD", "USD"),
            "mixed-cash" => SnapBalance.Replace("}]", "},{\"currency\":\"USD\",\"amount\":\"12\"}]"),
            "duplicate-key" => SnapBalance.Replace("\"cash\":", "\"cash\":null,\"cash\":"),
            _ => SnapBalance
        };
        var positions = failure switch
        {
            "nonzero-grant" => SnapPositions.Replace("\"units\":", "\"granted_units\":1e-29,\"units\":"),
            "unmapped-instrument" => SnapPositions.Replace("etf", "option"),
            "ambiguous-time" => SnapPositions.Replace("-04:00", ""),
            "no-positions" => SnapPositions.Replace("results", "error"),
            "malformed-number" => SnapPositions.Replace("10.5", "not-a-price"),
            "missing-quantity" => SnapPositions.Replace("units", "other"),
            "future-clock" => SnapPositions.Replace("2026-", "2188-"),
            _ => SnapPositions
        };
        using var reader = new SnapTradeSnapshotReader(Client("https://api.snaptrade.com/", Token,
            ("accounts/all", accounts), ($"accounts/{SnapAccount}/balances/v2", balance),
            ($"accounts/{SnapAccount}/positions/all", positions)), SnapAccount, Token);
        await Assert.ThrowsAsync<InvalidDataException>(() => reader.GetPortfolioSnapshotAsync(SnapAccount));
    }

    [Fact]
    public async Task Schwab_UsesTheMatchingHashAndPreservesTheShortWithoutEstimatingOpenPnl()
    {
        using var reader = new SchwabSnapshotReader(Client("https://api.schwabapi.com/trader/v1/", Token,
            ("accounts/accountNumbers", SchwabAccounts), ("accounts/opaque-id?fields=positions", SchwabAccount)),
            "1234", Token, "USD");

        var snapshot = await reader.GetPortfolioSnapshotAsync("1234");

        new BrokerageAccountSyncConformance("schwab", "1234").PartialComparison(snapshot, -25.11m, 332.22m, 0m, "USD");
        snapshot.ComparisonOnly.Should().BeTrue();
        snapshot.Account.Metadata!["currencyBasis"].Should().Be("operator-confirmed");
        snapshot.Account.Metadata.Values.Should().NotContain("opaque-id");
        var position = snapshot.Positions.Single();
        position.Quantity.Should().Be(-2.5m);
        position.ReportedUnrealizedPnl.Should().BeNull();
        position.ReportedMarketPrice.Should().BeNull();
        position.ReportedMarketValue.Should().Be(-32.5m);
    }

    [Theory]
    [InlineData("different-hash")]
    [InlineData("unsafe-hash")]
    [InlineData("duplicate-hash")]
    [InlineData("missing-positions")]
    [InlineData("conflicting-currency")]
    [InlineData("both-sides")]
    [InlineData("unknown-quantity")]
    public async Task Schwab_RefusesInsufficientAccountAndHoldingEvidence(string scenario)
    {
        var list = scenario switch
        {
            "unsafe-hash" => SchwabAccounts.Replace("opaque-id", "../orders"),
            "duplicate-hash" => SchwabAccounts.Replace("other", "opaque-id"),
            _ => SchwabAccounts
        };
        var data = scenario switch
        {
            "different-hash" => SchwabAccount.Replace("1234", "5678"),
            "missing-positions" => SchwabAccount.Replace("positions", "other"),
            "conflicting-currency" => SchwabAccount.Replace("\"type\"", "\"currency\":\"CAD\",\"type\""),
            "both-sides" => SchwabAccount.Replace("\"longQuantity\":0", "\"longQuantity\":2"),
            "unknown-quantity" => SchwabAccount.Replace("shortQuantity", "unknown"),
            _ => SchwabAccount
        };
        using var reader = new SchwabSnapshotReader(Client("https://api.schwabapi.com/trader/v1/", Token,
            ("accounts/accountNumbers", list), ("accounts/opaque-id?fields=positions", data)), "1234", Token, "USD");
        await Assert.ThrowsAsync<InvalidDataException>(() => reader.GetPortfolioSnapshotAsync("1234"));
    }

    [Fact]
    public async Task ClientPortal_OnlyDisclosesAssignedAccount_AndNeverSumsBaseWithCurrencySubledgers()
    {
        using var reader = new ClientPortalSnapshotReader(Client("https://localhost:5000/v1/api/", null,
            ("portfolio/accounts", PortalAccounts), ("portfolio/accounts", PortalAccounts),
            ("portfolio2/U1/positions", PortalPositions), ("portfolio/U1/ledger", PortalLedger)), "U1");

        (await reader.GetAccountsAsync()).Should().ContainSingle().Which.AccountId.Should().Be("U1");
        var snapshot = await reader.GetPortfolioSnapshotAsync("U1");

        new BrokerageAccountSyncConformance("ibkr-web", "U1").Portfolio(snapshot, 10m, 40m, null, "USD");
        snapshot.Account.Metadata!["environment"].Should().Be("gateway");
        snapshot.RetrievedAt.Should().Be(DateTimeOffset.FromUnixTimeSeconds(1754948718));
        snapshot.AccountSnapshot.Should().BeNull();
        snapshot.ComparisonOnly.Should().BeTrue();
        snapshot.Positions.Single().ReportedUnrealizedPnl.Should().Be(0m);
        snapshot.Positions.Single().PositionId.Should().Be("92746");
    }

    [Fact]
    public async Task ClientPortal_UsesOldestObservedTimeAcrossLedgerAndPositions()
    {
        var positions = PortalPositions.Replace("1767885880", "1700000000");
        using var reader = new ClientPortalSnapshotReader(Client("https://localhost:5000/v1/api/", null,
            ("portfolio/accounts", PortalAccounts), ("portfolio2/U1/positions", positions), ("portfolio/U1/ledger", PortalLedger)), "U1");

        var snapshot = await reader.GetPortfolioSnapshotAsync("U1");

        snapshot.RetrievedAt.Should().Be(DateTimeOffset.FromUnixTimeSeconds(1700000000));
    }

    [Theory]
    [InlineData("other-account")]
    [InlineData("account-changed")]
    [InlineData("different-unit")]
    [InlineData("duplicate")]
    [InlineData("unknown-asset")]
    [InlineData("missing-base")]
    [InlineData("demo")]
    [InlineData("missing-type")]
    [InlineData("future-ledger")]
    [InlineData("invalid-ledger")]
    [InlineData("future-position")]
    [InlineData("invalid-position")]
    public async Task ClientPortal_RequiresTheSameAccountAndUnambiguousBaseAmounts(string scenario)
    {
        var positions = scenario switch
        {
            "future-position" => PortalPositions.Replace("1767885880", "7000000000"),
            "invalid-position" => PortalPositions.Replace("1767885880", "false"),
            "duplicate" => PortalPositions[..^1] + "," + PortalPositions[1..],
            "different-unit" => PortalPositions.Replace("USD", "GBp"),
            "unknown-asset" => PortalPositions.Replace("STK", "OPT"),
            _ => PortalPositions
        };
        var accounts = scenario switch
        {
            "demo" => PortalAccounts.Replace("INDIVIDUAL", "DEMO"),
            "missing-type" => PortalAccounts.Replace("type", "other"),
            _ => PortalAccounts
        };
        var ledger = scenario switch
        {
            "future-ledger" => PortalLedger.Replace("1754948718", "7000000000"),
            "invalid-ledger" => PortalLedger.Replace("1754948718", "null"),
            "account-changed" => PortalLedger.Replace("U1", "U2"),
            "missing-base" => PortalLedger.Replace("BASE", "CAD"),
            _ => PortalLedger
        };
        using var reader = new ClientPortalSnapshotReader(Client("https://localhost:5000/v1/api/", null,
            ("portfolio/accounts", accounts), ("portfolio2/U1/positions", positions), ("portfolio/U1/ledger", ledger)), "U1");
        await Assert.ThrowsAsync<InvalidDataException>(() => reader.GetPortfolioSnapshotAsync(scenario == "other-account" ? "U2" : "U1"));
    }

    [Theory]
    [InlineData("snaptrade", HttpStatusCode.Unauthorized)]
    [InlineData("snaptrade", HttpStatusCode.Forbidden)]
    [InlineData("schwab", HttpStatusCode.Unauthorized)]
    [InlineData("schwab", HttpStatusCode.Forbidden)]
    public async Task AccessLostAfterDiscovery_StopsAtTheRestrictedAccount(string provider, HttpStatusCode refusal)
    {
        var snap = provider == "snaptrade";
        var account = snap ? SnapAccount : "1234";
        var attempts = new List<HttpMethod>();
        using var handler = new StubHttpMessageHandler(request =>
        {
            attempts.Add(request.Method);
            return attempts.Count == 1
                ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(snap ? SnapAccounts : SchwabAccounts) }
                : new HttpResponseMessage(refusal) { Content = new StringContent(Token), ReasonPhrase = Token };
        });
        using var client = new HttpClient(handler);
        using BrokerageSnapshotReader reader = snap
            ? new SnapTradeSnapshotReader(client, account, Token)
            : new SchwabSnapshotReader(client, account, Token, "USD");

        await new BrokerageAccountSyncConformance(provider, account).RefusedPortfolioAsync(reader, refusal, attempts, 2, Token);
    }

    [Fact]
    public async Task Refusal_DoesNotEchoProviderTextOrCredentialsAndDoesNotRetry()
    {
        using var handler = new StubHttpMessageHandler(_ => new HttpResponseMessage(HttpStatusCode.Unauthorized)
        {
            Content = new StringContent(Token),
            ReasonPhrase = Token
        });
        using var reader = new SnapTradeSnapshotReader(new HttpClient(handler), SnapAccount, Token);
        var error = await Assert.ThrowsAsync<HttpRequestException>(() => reader.GetAccountsAsync());
        error.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        error.ToString().Should().NotContain(Token);
        handler.CallCount.Should().Be(1);
    }

    [Fact]
    public async Task CancelledAndMalformedRequests_NeverReachTheProvider()
    {
        using var handler = new StubHttpMessageHandler(_ => throw new InvalidOperationException());
        using var client = new HttpClient(handler);
        using var reader = new SnapTradeSnapshotReader(client, SnapAccount, Token);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => reader.GetAccountsAsync(new CancellationToken(true)));
        await Assert.ThrowsAsync<InvalidDataException>(() => reader.GetPortfolioSnapshotAsync("../orders"));
        Assert.Throws<ArgumentException>(() => new SchwabSnapshotReader(client, "1234", Token, ""));
        Assert.Throws<ArgumentException>(() => new SnapTradeSnapshotReader(client, SnapAccount, null!));
        Assert.Throws<ArgumentException>(() => new SchwabSnapshotReader(client, "1234", null!, "USD"));
        Assert.Throws<ArgumentException>(() => new SnapTradeSnapshotReader(client, SnapAccount, "token\r\n"));
        handler.CallCount.Should().Be(0);
    }

    private static HttpClient Client(string origin, string? token, params (string Route, string Body)[] steps)
    {
        var index = 0;
        return new HttpClient(new StubHttpMessageHandler(request =>
        {
            var step = steps[index++];
            request.Method.Should().Be(HttpMethod.Get);
            request.RequestUri!.AbsoluteUri.Should().Be(origin + step.Route);
            (request.Headers.Authorization?.ToString()).Should().Be(token is null ? null : "Bearer " + token);
            request.Headers.Contains("Cookie").Should().BeFalse();
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(step.Body, Encoding.UTF8, "application/json") };
        }));
    }
}

internal static class BrokerageSnapshotSamples
{
    internal const string SnapAccount = "11111111-1111-4111-8111-111111111111";
    internal const string Token = "synthetic-read";
    internal const string SnapAccounts = """
        {"results":[
          {"kind":"investment","is_paper":false,"id":"11111111-1111-4111-8111-111111111111","status":"open","net_value":{"currency":"CAD"}},
          {"kind":"deposit","id":"excluded"},
          {"kind":"investment","id":"paper","is_paper":true},
          {"kind":"investment","id":"unknown"},
          {"kind":"investment","is_paper":false,"id":"closed","status":"closed"}]}
        """;
    internal const string SnapBalance = """
        {"account_id":"11111111-1111-4111-8111-111111111111","net_value":{"currency":"CAD","amount":"13.001"},
         "cash":[{"currency":"CAD","amount":"0.00"}],"buying_power":null,
         "data_freshness":{"as_of":"2026-06-05T20:00:00.500Z"}}
        """;
    internal const string SnapPositions = """
        {"data_freshness":{"as_of":"2026-06-05T14:35:00-04:00"},"results":[
          {"instrument":{"id":"instrument-id","kind":"etf","symbol":"HOLD"},"currency":"CAD",
           "units":"0.12345678901234567","price":"10.5","cost_basis":null}]}
        """;
    internal const string SchwabAccounts = """[{"accountNumber":"1234","hashValue":"opaque-id"},{"accountNumber":"5678","hashValue":"other"}]""";
    internal const string SchwabAccount = """
        {"securitiesAccount":{"accountNumber":"1234","type":"MARGIN",
          "currentBalances":{"cashBalance":-25.11,"liquidationValue":332.22,"buyingPower":0},
          "positions":[{"instrument":{"symbol":"HOLD","assetType":"EQUITY","cusip":"test-id"},
            "longQuantity":0,"shortQuantity":2.5,"averagePrice":12.4,"marketValue":-32.5,"currentDayProfitLoss":44}]}}
        """;
    internal const string PortalAccounts = """[{"accountId":"U1","id":"U1","currency":"USD","type":"INDIVIDUAL"},{"accountId":"U2","currency":"EUR"}]""";
    internal const string PortalPositions = """
        [{"assetClass":"STK","secType":"STK","conid":92746,"description":"HOLD","currency":"USD",
          "timestamp":1767885880,"position":3,"avgPrice":10,"marketPrice":10,"marketValue":30,"unrealizedPnl":0}]
        """;
    internal const string PortalLedger = """
        {"BASE":{"acctcode":"U1","currency":"BASE","timestamp":1754948718,"cashbalance":10,"netliquidationvalue":40},
         "USD":{"acctcode":"U1","currency":"USD","cashbalance":8,"netliquidationvalue":38}}
        """;
}
