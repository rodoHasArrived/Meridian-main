using System.Net;
using System.Text;
using System.Text.Json;
using Meridian.Tools.FinancialConnectionCheck;
using static Meridian.Tests.Infrastructure.Providers.Brokerage.BrokerageSnapshotSamples;

namespace Meridian.Tests.Integration;

[Trait("Category", "Unit")]
public sealed class FinancialConnectionCheckTests
{
    private const string Deposit = """
        {"item":{"item_id":"private-item"},"accounts":[{"account_id":"private-bank","type":"depository",
            "balances":{"current":0,"iso_currency_code":"USD"}}],"request_id":"private-request"}
        """;
    private const string Transactions = """
        {"added":[],"modified":[],"removed":[{"transaction_id":"private-entry","account_id":"private-bank"}],
         "has_more":true,"next_cursor":"private-cursor","request_id":"private-request"}
        """;
    private const string Holdings = """
        {"item":{"item_id":"private-item"},"accounts":[{"account_id":"private-bank","type":"investment"}],
         "holdings":[{"account_id":"private-bank","security_id":"private-security","quantity":2.3}],
         "securities":[],"request_id":"private-request"}
        """;
    private const string Account = """
        {"account_number":"private-broker","id":"private-uuid","status":"ACTIVE","cash":"0","equity":"17",
         "buying_power":"0","currency":"USD","trading_blocked":false,"account_blocked":false}
        """;
    private const string BridgeAccount = """
        {"providerId":"robinhood","accountId":"private-bridge","displayName":"private-name","currency":"USD",
         "status":"active","retrievedAt":"2026-12-01T12:00:00Z"}
        """;

    // Deliberately configure several providers at once to catch cross-provider credentials or implicit reads.
    private static Dictionary<string, string> Settings() => new(StringComparer.Ordinal)
    {
        ["MERIDIAN_VERIFY_PLAID_CLIENT_ID"] = "private-client",
        ["MERIDIAN_VERIFY_PLAID_SECRET"] = "private-secret",
        ["MERIDIAN_VERIFY_PLAID_ACCESS_TOKEN"] = "access-sandbox-private-token",
        ["MERIDIAN_VERIFY_PLAID_ITEM_ID"] = "private-item",
        ["MERIDIAN_VERIFY_PLAID_ACCOUNT_IDS"] = "private-bank",
        ["MERIDIAN_VERIFY_ALPACA_ACCOUNT_ID"] = "private-broker",
        ["MERIDIAN_VERIFY_ALPACA_KEY_ID"] = "private-key",
        ["MERIDIAN_VERIFY_ALPACA_SECRET_KEY"] = "private-secret",
        ["MERIDIAN_VERIFY_SNAPTRADE_ACCOUNT_ID"] = SnapAccount,
        ["MERIDIAN_VERIFY_SNAPTRADE_ACCESS_TOKEN"] = Token,
        ["MERIDIAN_VERIFY_SCHWAB_ACCOUNT_ID"] = "1234",
        ["MERIDIAN_VERIFY_SCHWAB_ACCESS_TOKEN"] = Token,
        ["MERIDIAN_VERIFY_SCHWAB_CURRENCY"] = "USD",
        ["MERIDIAN_VERIFY_IBKR_WEB_ACCOUNT_ID"] = "U1",
        ["MERIDIAN_VERIFY_IBKR_ACCOUNT_ID"] = "DU123",
        ["MERIDIAN_VERIFY_IBKR_PORT"] = "7497",
        ["MERIDIAN_VERIFY_IBKR_CLIENT_ID"] = "85",
        ["MERIDIAN_VERIFY_IBKR_READ_ONLY"] = "1",
        ["MERIDIAN_VERIFY_ROBINHOOD_ACCOUNT_ID"] = "private-bridge",
        ["MERIDIAN_VERIFY_ROBINHOOD_BRIDGE_PORT"] = "8443",
        ["MERIDIAN_VERIFY_ROBINHOOD_ACCESS_TOKEN"] = Token
    };

    [Fact]
    public async Task AmbiguousOrMissingOptIn_DoesNotEvenReadTheSettingsOrReflectArguments()
    {
        string[][] invocations = [[], ["--read-only"], ["alpaca:paper"], ["--read-only", "private-argument"],
            ["--read-only", "alpaca:paper", "schwab:live"], ["--read-only", "all"], ["--read-only", "plaid-bank:live"]];
        foreach (var args in invocations)
        {
            var receipt = await ConnectionCheck.RunAsync(args, _ => throw new InvalidOperationException(), default);
            Assert.Equal("invalid-invocation", receipt.Status);
            Assert.Equal(2, receipt.ExitCode);
            Assert.Null(receipt.Target);
            AssertPrivate(receipt);
        }
    }

    [Fact]
    public async Task ConfigurationOnly_DoesNotConstructATransportOrCertifyARead()
    {
        var settings = Settings();
        var names = new List<string>();
        var result = await ConnectionCheck.RunAsync(["--check-config", "alpaca:live"],
            name => { names.Add(name); return settings.GetValueOrDefault(name); }, default,
            () => throw new InvalidOperationException());
        Assert.Equal("configuration-only", result.Status);
        Assert.Equal(0, result.ExitCode);
        Assert.Null(result.Scope);
        Assert.All(names, name => Assert.StartsWith("MERIDIAN_VERIFY_ALPACA_", name));
    }

    [Theory]
    [InlineData("plaid-bank:production", "PLAID_ACCESS_TOKEN", "access-sandbox-private-token")]
    [InlineData("plaid-bank:sandbox", "PLAID_ACCOUNT_IDS", "abc,abc")]
    [InlineData("plaid-investments:sandbox", "PLAID_ACCOUNT_IDS", "abc,def")]
    [InlineData("alpaca:paper", "ALPACA_ACCOUNT_ID", "unknown")]
    [InlineData("alpaca:live", "ALPACA_KEY_ID", "")]
    [InlineData("snaptrade:live", "SNAPTRADE_ACCOUNT_ID", "not-a-guid")]
    [InlineData("schwab:live", "SCHWAB_CURRENCY", "EUR")]
    [InlineData("schwab:live", "SCHWAB_ACCESS_TOKEN", "private\r\nother")]
    [InlineData("ibkr-web:gateway", "IBKR_WEB_ACCOUNT_ID", "DU1234")]
    [InlineData("ibkr:live", "IBKR_ACCOUNT_ID", "DU1234")]
    [InlineData("ibkr:paper", "IBKR_READ_ONLY", "0")]
    [InlineData("ibkr:paper", "IBKR_PORT", "7496")]
    [InlineData("robinhood:bridge", "ROBINHOOD_ACCOUNT_ID", "a/../orders")]
    [InlineData("robinhood:bridge", "ROBINHOOD_BRIDGE_PORT", "5000")]
    public async Task InvalidConfiguration_StopsBeforeConnecting(string target, string suffix, string value)
    {
        var settings = Settings();
        settings["MERIDIAN_VERIFY_" + suffix] = value;
        var result = await ConnectionCheck.RunAsync(["--read-only", target], settings.GetValueOrDefault, default,
            () => throw new InvalidOperationException());
        Assert.Equal("invalid-configuration", result.Status);
        Assert.Equal(2, result.ExitCode);
        AssertPrivate(result);
    }

    [Fact]
    public async Task Tws_ConfigurationRequiresVendorSdkEvenWithValidSettings()
    {
        var result = await ConnectionCheck.RunAsync(["--check-config", "ibkr:paper"], Settings().GetValueOrDefault, default);
        // A vendor build can pass this check, but never produce read evidence without a separate invocation.
        Assert.Contains(result.Status, new[] { "configuration-only", "vendor-sdk-required" });
        Assert.Null(result.Scope);
    }

    [Theory]
    [InlineData("sandbox")]
    [InlineData("production")]
    public async Task Plaid_ConfirmsTheItemAndExactDepositSetBeforeReadingBalances(string environment)
    {
        var settings = Settings();
        settings["MERIDIAN_VERIFY_PLAID_ACCESS_TOKEN"] = $"access-{environment}-private-token";
        var server = new Server(Deposit, Deposit);
        var receipt = await Check("plaid-bank:" + environment, server, settings);
        Verified(receipt, "deposit-balances");
        Assert.Equal(new[] { $"https://{environment}.plaid.com/accounts/get",
            $"https://{environment}.plaid.com/accounts/balance/get" }, server.Urls);
        Assert.All(server.Requests, request =>
        {
            Assert.Equal(HttpMethod.Post, request.Method);
            using var body = JsonDocument.Parse(request.Body);
            Assert.Equal(settings["MERIDIAN_VERIFY_PLAID_ACCESS_TOKEN"], body.RootElement.GetProperty("access_token").GetString());
        });
    }

    [Fact]
    public async Task Plaid_TransactionsAndInvestmentsAreSeparateExplicitReads()
    {
        var server = new Server(Deposit, Transactions);
        Verified(await Check("plaid-transactions:sandbox", server), "first-transaction-page");
        Assert.Equal(2, server.Requests.Count);
        Assert.EndsWith("/transactions/sync", server.Urls.Last());
        Assert.DoesNotContain("private-cursor", server.Requests.Last().Body);

        server = new Server(Holdings);
        Verified(await Check("plaid-investments:sandbox", server), "investment-holdings");
        Assert.EndsWith("/investments/holdings/get", Assert.Single(server.Urls));
        Assert.Contains("\"account_ids\":[\"private-bank\"]", server.Requests.Single().Body);
    }

    [Fact]
    public async Task Plaid_RejectsLapsedConsentOrMismatchedScopeBeforeAnotherRead()
    {
        foreach (var first in new[] {
            Deposit.Replace("private-item", "different"),
            Deposit.Replace("depository", "credit"),
            Deposit.Replace("private-bank", "unselected"),
            Deposit.Replace("\"item_id\"", "\"consent_expiration_time\":\"2020-01-01T00:00:00Z\",\"item_id\""),
            Deposit.Replace("\"item_id\"", "\"error\":{\"error_code\":\"ITEM_LOGIN_REQUIRED\"},\"item_id\"")
        })
        {
            var server = new Server(first, Deposit);
            Refused(await Check("plaid-bank:sandbox", server));
            Assert.Single(server.Urls);
        }
    }

    [Fact]
    public async Task Plaid_RejectsIncompleteAmbiguousOrOutOfScopeFinancialResponses()
    {
        foreach (var last in new[] {
            Deposit.Replace("private-item", "other"),
            Deposit.Replace("private-bank", "other"),
            Deposit.Replace("USD", "ZZZ"),
            Deposit.Replace(":0", ":null"),
            Deposit.Replace(":0", ":42,\"current\":0"),
            Deposit.Replace(":0", ":42,\"Current\":0"),
            Deposit.Replace("\"item_id\"", "\"Error\":{\"error_code\":\"ITEM_LOGIN_REQUIRED\"},\"item_id\""),
            Deposit.Replace("\"item_id\"", "\"ITEM_ID\":\"other\",\"item_id\"")
        })
            Refused(await Check("plaid-bank:sandbox", new Server(Deposit, last)));
        Refused(await Check("plaid-transactions:sandbox", new Server(Deposit, Transactions.Replace("private-bank", "other"))));
        Refused(await Check("plaid-transactions:sandbox", new Server(Deposit, Transactions.Replace("private-cursor", ""))));
        Refused(await Check("plaid-investments:sandbox", new Server(Holdings.Replace("private-bank", "other"))));
    }

    [Theory]
    [InlineData("paper", "https://paper-api.alpaca.markets")]
    [InlineData("live", "https://api.alpaca.markets")]
    public async Task Alpaca_UsesOnlySelectedCredentialsOnTheSelectedOrigin(string environment, string origin)
    {
        var server = new Server(Account, "[]");
        Verified(await Check("alpaca:" + environment, server), "cash-equity-position-list");
        Assert.Equal(new[] { origin + "/v2/account", origin + "/v2/positions" }, server.Urls);
        Assert.All(server.Requests, request =>
        {
            Assert.Equal(HttpMethod.Get, request.Method);
            Assert.Equal("private-key", request.Key);
        });
    }

    [Fact]
    public async Task Alpaca_RejectsAnotherAccountOrAnUnreportedBalance()
    {
        var server = new Server(Account.Replace("private-broker", "other"), "[]");
        Refused(await Check("alpaca:paper", server));
        Assert.Single(server.Urls);
        Refused(await Check("alpaca:paper", new Server(Account.Replace("\"cash\":\"0\",", ""), "[]")));
    }

    [Fact]
    public async Task ComparisonReaders_VerifyTheRequestedAccountAndOnlyReadHoldingsAndCash()
    {
        var snap = new Server(SnapAccounts, SnapBalance, SnapPositions);
        var schwab = new Server(SchwabAccounts, SchwabAccount);
        var portal = new Server(PortalAccounts, PortalPositions, PortalLedger);
        Verified(await Check("snaptrade:live", snap), "cash-equity-position-list");
        Verified(await Check("schwab:live", schwab), "cash-equity-position-list");
        Verified(await Check("ibkr-web:gateway", portal), "cash-equity-position-list");
        Assert.All(snap.Requests.Concat(schwab.Requests), request => Assert.Equal("Bearer " + Token, request.Authorization));
        Assert.All(portal.Requests, request => Assert.Null(request.Authorization));
        Assert.All(snap.Requests.Concat(schwab.Requests).Concat(portal.Requests), request => Assert.Equal(HttpMethod.Get, request.Method));
        Refused(await Check("schwab:live", new Server(SchwabAccounts, SchwabAccount.Replace("1234", "5678"))));
        Refused(await Check("ibkr-web:gateway", new Server(PortalAccounts, PortalPositions, PortalLedger.Replace("U1", "U2"))));
        Refused(await Check("snaptrade:live", new Server(SnapAccounts, SnapBalance.Replace(SnapAccount, "other"), SnapPositions)));
    }

    [Fact]
    public async Task Bridge_RequiresFreshScopedCompleteEvidence()
    {
        static string Snapshot(DateTimeOffset time) => $$"""
            {"account":{{BridgeAccount}},"balance":{"cash":0,"equity":1,"buyingPower":0,"currency":"USD"},
              "positions":[],"isComplete":true,"retrievedAt":"{{time:O}}"}
            """;

        var accounts = $"[{BridgeAccount}]";
        var server = new Server(accounts, Snapshot(DateTimeOffset.UtcNow));
        Verified(await Check("robinhood:bridge", server), "cash-equity-position-list");
        Assert.All(server.Requests, request => Assert.Equal("Bearer " + Token, request.Authorization));
        Refused(await Check("robinhood:bridge", new Server(accounts, Snapshot(DateTimeOffset.UtcNow.AddHours(-1)))));
        Refused(await Check("robinhood:bridge", new Server(accounts,
            Snapshot(DateTimeOffset.UtcNow).Replace("private-bridge", "other"))));
        var snapshot = Snapshot(DateTimeOffset.UtcNow);
        Refused(await Check("robinhood:bridge", new Server(accounts.Replace("USD", "CAD"), snapshot)));
        Refused(await Check("robinhood:bridge", new Server(accounts,
            snapshot.Replace("[]", """[{"symbol":"TEST"}]"""))));
        const string nested = """
            "accountSnapshot":{"accountId":"private-bridge","providerId":"robinhood","currency":"USD",
            "cash":0,"equity":1,"buyingPower":0},
            """;
        var withDetails = snapshot.Replace("\"positions\"", nested + "\"positions\"");
        Verified(await Check("robinhood:bridge", new Server(accounts, withDetails)), "cash-equity-position-list");
        foreach (var details in new[] { nested.Replace("private-bridge", "other"), nested.Replace("robinhood", "other"),
            nested.Replace("USD", "CAD"), nested.Replace("\"equity\":1", "\"equity\":2") })
            Refused(await Check("robinhood:bridge", new Server(accounts, withDetails.Replace(nested, details))));
    }

    [Fact]
    public async Task Failures_NeverReflectSecretsOrTurnIntoEvidence()
    {
        foreach (var status in new[] { HttpStatusCode.Redirect, HttpStatusCode.PartialContent,
            HttpStatusCode.Forbidden, HttpStatusCode.TooManyRequests })
        {
            var server = new Server("private-body") { Status = status };
            Refused(await Check("alpaca:paper", server));
            Assert.Single(server.Requests);
        }
        Refused(await Check("alpaca:paper", new Server("private-body")));
        Refused(await Check("alpaca:paper", new Server() { Failure = new InvalidOperationException("private-secret") }));
        var timeout = await Check("alpaca:paper", new Server() { Failure = new TaskCanceledException("private-token") });
        Assert.Equal("timeout", timeout.Status);
        Refused(timeout);
        var cancelled = await ConnectionCheck.RunAsync(["--read-only", "plaid-bank:production"],
            _ => throw new InvalidOperationException(), new CancellationToken(true));
        Assert.Equal("cancelled", cancelled.Status);
    }

    [Theory]
    [InlineData("alpaca:paper", "POST", "https://paper-api.alpaca.markets/v2/orders")]
    [InlineData("alpaca:paper", "GET", "https://api.alpaca.markets/v2/account")]
    [InlineData("alpaca:live", "GET", "https://api.alpaca.markets/v2/account?override=1")]
    [InlineData("alpaca:live", "GET", "https://api.alpaca.markets.example.org/v2/account")]
    [InlineData("plaid-bank:sandbox", "POST", "https://sandbox.plaid.com/transfer/create")]
    [InlineData("plaid-bank:sandbox", "POST", "https://sandbox.plaid.com/item/remove")]
    [InlineData("plaid-bank:sandbox", "POST", "https://production.plaid.com/accounts/get")]
    [InlineData("plaid-bank:sandbox", "POST", "https://sandbox.plaid.com/accounts/balance/get")]
    [InlineData("robinhood:bridge", "GET", "http://localhost:8443/accounts")]
    [InlineData("ibkr-web:gateway", "POST", "https://localhost:5000/v1/api/iserver/account/U1/orders")]
    public async Task UnexpectedDestinationsOrWrites_AreBlockedBeforeTransport(string target, string method, string url)
    {
        var server = new Server("{}");
        using var guard = new VerificationTransport(new(target, Settings().GetValueOrDefault), server);
        using var http = guard.CreateClient("test");
        using var request = new HttpRequestMessage(new HttpMethod(method), url);
        if (method == "POST")
            request.Content = new StringContent("{}", Encoding.UTF8, "application/json");
        await Assert.ThrowsAsync<InvalidOperationException>(() => http.SendAsync(request));
        Assert.Empty(server.Requests);
    }

    [Fact]
    public async Task NoRedirectCookiesProxyOrExtraRequests()
    {
        using var sockets = VerificationTransport.NewHandler();
        Assert.False(sockets.AllowAutoRedirect);
        Assert.False(sockets.UseCookies);
        Assert.False(sockets.UseProxy);
        Assert.Null(sockets.SslOptions.RemoteCertificateValidationCallback);
        var server = new Server(Account, "[]", "[]");
        using var guard = new VerificationTransport(new("alpaca:paper", Settings().GetValueOrDefault), server);
        using var http = guard.CreateClient("test");
        using var account = await http.GetAsync("https://paper-api.alpaca.markets/v2/account");
        using var positions = await http.GetAsync("https://paper-api.alpaca.markets/v2/positions");
        Assert.True(guard.Complete);
        await Assert.ThrowsAsync<InvalidOperationException>(() => http.GetAsync("https://paper-api.alpaca.markets/v2/positions"));
        Assert.Equal(2, server.Requests.Count);
    }

    private static Task<VerificationReceipt> Check(string target, Server server, Dictionary<string, string>? settings = null)
        => ConnectionCheck.RunAsync(["--read-only", target], (settings ?? Settings()).GetValueOrDefault, default, () => server);

    private static void Verified(VerificationReceipt receipt, string scope)
    {
        Assert.Equal("read-verified", receipt.Status);
        Assert.Equal(scope, receipt.Scope);
        Assert.Equal(0, receipt.ExitCode);
        AssertPrivate(receipt);
    }

    private static void Refused(VerificationReceipt receipt)
    {
        Assert.Equal(1, receipt.ExitCode);
        Assert.NotEqual("read-verified", receipt.Status);
        Assert.Null(receipt.Scope);
        AssertPrivate(receipt);
    }

    private static void AssertPrivate(VerificationReceipt receipt)
    {
        var json = JsonSerializer.Serialize(receipt, JsonSerializerOptions.Web);
        foreach (var word in new[] { "private-", Token, SnapAccount, "opaque-id", "cashBalance", "positions\":", "HOLD" })
            Assert.DoesNotContain(word, json);
    }

    private sealed record Request(HttpMethod Method, string Url, string? Authorization, string? Key, string Body);

    private sealed class Server(params string[] bodies) : HttpMessageHandler
    {
        internal HttpStatusCode Status { get; init; } = HttpStatusCode.OK;
        internal Exception? Failure { get; init; }
        internal List<Request> Requests { get; } = [];
        internal IEnumerable<string> Urls => Requests.Select(r => r.Url);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            if (Failure is not null)
                throw Failure;
            var body = request.Content is null ? "" : await request.Content.ReadAsStringAsync(ct);
            var index = Requests.Count;
            Requests.Add(new(request.Method, request.RequestUri!.AbsoluteUri, request.Headers.Authorization?.ToString(),
                request.Headers.TryGetValues("APCA-API-KEY-ID", out var values) ? values.Single() : null, body));
            return new HttpResponseMessage(Status) { Content = new StringContent(bodies[index], Encoding.UTF8, "application/json") };
        }
    }
}
