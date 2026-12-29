using System.Net;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using Meridian.Contracts.Plaid;
using Meridian.Infrastructure.Adapters.Plaid;
using Xunit;

namespace Meridian.Tests.Infrastructure.Providers;

public sealed class PlaidHttpClientTransferTests
{
    private static readonly PlaidClientCredentials SandboxCredentials = new("client-id", "secret", PlaidEnvironmentDto.Sandbox);

    [Theory]
    [InlineData("USD", null, "USD")]
    [InlineData("CAD", null, "CAD")]
    [InlineData(null, null, null)]
    [InlineData("GBp", null, null)]
    [InlineData("ZZZ", null, null)]
    [InlineData("USD", "BTC", null)]
    public async Task Investments_RequireUnambiguousMajorCurrencyOnBothReads(string? iso, string? unofficial, string? expected)
    {
        var record = new
        {
            account_id = "one",
            security_id = "s",
            quantity = 1.002m,
            institution_value = 10.001m,
            iso_currency_code = iso,
            unofficial_currency_code = unofficial,
            investment_transaction_id = "trade",
            name = "Synthetic",
            type = "buy",
            date = "2026-12-20",
            amount = 10.001m
        };
        var body = JsonSerializer.Serialize(new
        {
            request_id = "read",
            item = new { item_id = "item" },
            accounts = new[] { new { account_id = "one", type = "investment" } },
            holdings = new[] { record },
            investment_transactions = new[] { record },
            securities = Array.Empty<object>()
        });
        using var http = new HttpClient(new RecordingHandler(body));
        var client = new PlaidHttpClient(http);
        var read = await client.ReadHoldingsAsync(SandboxCredentials, "synthetic", "item", "one", default);
        var holding = read.Holdings.Should().ContainSingle().Subject;
        holding.Currency.Should().Be(expected);
        holding.MarketValue.Should().Be(10.001m);
        var legacy = await client.GetInvestmentsAsync(SandboxCredentials, "synthetic", default);
        legacy.Holdings.Should().ContainSingle().Which.Currency.Should().Be(expected);
        legacy.Transactions.Should().ContainSingle().Which.Currency.Should().Be(expected);
    }

    [Theory]
    [InlineData("1e-29", "1")]
    [InlineData("1", "1.00000000000000000000000000001")]
    [InlineData("1", "1e40")]
    public async Task Holdings_DoesNotRetainARoundedQuantityOrMarketValue(string quantity, string value)
    {
        var body = $$"""
            {"request_id":"read","item":{"item_id":"item"},
             "accounts":[{"account_id":"one","type":"investment"}],
             "holdings":[{"account_id":"one","security_id":"s","quantity":{{quantity}},"institution_value":{{value}}}],
             "securities":[]}
            """;
        using var http = new HttpClient(new RecordingHandler(body));
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            new PlaidHttpClient(http).ReadHoldingsAsync(SandboxCredentials, "synthetic", "item", "one", default));
    }

    [Fact]
    public async Task Holdings_ReadsOnlyOneVerifiedAccount_PreservesMissingCurrencyAndTheReportedDate()
    {
        const string body = """
            {"request_id":"read","item":{"item_id":"item"},
             "accounts":[{"account_id":"one","type":"investment"}],
             "holdings":[{"account_id":"one","security_id":"s","quantity":1.2501,"institution_price_as_of":"2026-12-20"}],
             "securities":[{"security_id":"s","ticker_symbol":"AAA","isin":"reported-id"}]}
            """;
        var handler = new RecordingHandler(body);
        using var http = new HttpClient(handler);
        var client = new PlaidHttpClient(http);
        var result = await client.ReadHoldingsAsync(SandboxCredentials, "synthetic", "item", "one", default);
        handler.LastUri!.AbsolutePath.Should().Be("/investments/holdings/get");
        using var request = JsonDocument.Parse(handler.LastBody!);
        request.RootElement.GetProperty("options").GetProperty("account_ids").EnumerateArray()
            .Select(a => a.GetString()).Should().Equal("one");
        var row = result.Holdings.Should().ContainSingle().Subject;
        row.Currency.Should().BeNull();
        row.Quantity.Should().Be(1.2501m);
        row.Symbol.Should().Be("AAA");
        row.Isin.Should().Be("reported-id");
        row.PriceDate.Should().Be(new DateOnly(2026, 12, 20));

        await Assert.ThrowsAsync<InvalidDataException>(() =>
            client.ReadHoldingsAsync(SandboxCredentials, "synthetic", "other", "one", default));
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            client.ReadHoldingsAsync(SandboxCredentials, "synthetic", "item", "two", default));
        using var missingQuantity = new HttpClient(new RecordingHandler(body.Replace("1.2501", "null", StringComparison.Ordinal)));
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            new PlaidHttpClient(missingQuantity).ReadHoldingsAsync(SandboxCredentials, "synthetic", "item", "one", default));
    }

    [Theory]
    [InlineData("\"error\":{\"error_code\":\"ITEM_LOGIN_REQUIRED\"}")]
    [InlineData("\"consent_expiration_time\":\"2020-01-01T00:00:00Z\"")]
    public async Task Holdings_VerifiedAccessLossInSuccessResponseDisablesItem(string status)
    {
        var body = "{\"item\":{\"item_id\":\"item\"," + status + "}}";
        using var http = new HttpClient(new RecordingHandler(body));
        var client = new PlaidHttpClient(http);
        var failure = await Assert.ThrowsAsync<PlaidProviderException>(() =>
            client.ReadHoldingsAsync(SandboxCredentials, "synthetic", "item", "one", default));
        failure.ItemAccessLost.Should().BeTrue();
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            client.ReadHoldingsAsync(SandboxCredentials, "synthetic", "different", "one", default));
    }

    [Theory]
    [InlineData("depository", "one", true)]
    [InlineData("investment", "one", false)]
    [InlineData("unknown", "one", false)]
    [InlineData("depository", "two", false)]
    public async Task BankApprovalVerifiesTheItemAndEveryDepositoryAccount(string type, string id, bool allowed)
    {
        var body = JsonSerializer.Serialize(new { item = new { item_id = "item" }, accounts = new[] { new { account_id = id, type } } });
        var handler = new RecordingHandler(body);
        using var http = new HttpClient(handler);
        var client = new PlaidHttpClient(http);
        (await client.VerifyDepositsAsync(SandboxCredentials, "synthetic", "item", new HashSet<string> { "one" }, default))
            .Matches.Should().Be(allowed);
        handler.LastUri!.AbsolutePath.Should().Be("/accounts/get");
    }

    [Fact]
    public async Task RemoveItem_RequiresAConfirmedResponse()
    {
        var handler = new RecordingHandler("""{"request_id":"revocation-receipt"}""");
        using var client = new HttpClient(handler);
        var result = await new PlaidHttpClient(client).RemoveItemAsync(SandboxCredentials, "synthetic", default);
        result.Should().Be("revocation-receipt");
        handler.LastUri!.AbsolutePath.Should().Be("/item/remove");
        using var malformed = new HttpClient(new RecordingHandler("{}"));
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            new PlaidHttpClient(malformed).RemoveItemAsync(SandboxCredentials, "synthetic", default));
    }

    [Fact]
    public async Task AuthorizeTransfer_SendsIdempotencyKeyAndAccountHolderLegalName()
    {
        var handler = new RecordingHandler("""{"authorization":{"id":"auth-1","decision":"approved"}}""");
        var client = new PlaidHttpClient(new HttpClient(handler));
        var paymentId = Guid.NewGuid();

        var result = await client.AuthorizeTransferAsync(
            SandboxCredentials,
            "access-token",
            Request(paymentId, requestedBy: "operator-jane"),
            new PlaidTransferAuthorizationContext("Meridian Ops LLC", $"meridian-pay-{paymentId:N}"));

        result.Approved.Should().BeTrue();
        handler.LastUri!.AbsoluteUri.Should().Be("https://sandbox.plaid.com/transfer/authorization/create");
        using var body = JsonDocument.Parse(handler.LastBody!);
        body.RootElement.GetProperty("idempotency_key").GetString().Should().Be($"meridian-pay-{paymentId:N}");
        body.RootElement.GetProperty("user").GetProperty("legal_name").GetString().Should().Be("Meridian Ops LLC");
        handler.LastBody.Should().NotContain("operator-jane");
    }

    [Fact]
    public async Task AuthorizeTransfer_RejectsIdempotencyKeyLongerThanPlaidLimit()
    {
        var handler = new RecordingHandler("""{"authorization":{"id":"auth-1","decision":"approved"}}""");
        var client = new PlaidHttpClient(new HttpClient(handler));

        var act = () => client.AuthorizeTransferAsync(
            SandboxCredentials,
            "access-token",
            Request(Guid.NewGuid()),
            new PlaidTransferAuthorizationContext("Meridian Ops LLC", new string('k', PlaidHttpClient.MaxIdempotencyKeyLength + 1)));

        await act.Should().ThrowAsync<ArgumentException>();
        handler.LastUri.Should().BeNull();
    }

    [Fact]
    public async Task CreateTransfer_UsesAuthorizationIdAndShortDescription()
    {
        var handler = new RecordingHandler("""{"transfer":{"id":"transfer-1","status":"pending"}}""");
        var client = new PlaidHttpClient(new HttpClient(handler));

        var result = await client.CreateTransferAsync(SandboxCredentials, "access-token", Request(Guid.NewGuid()), "auth-1");

        result.TransferId.Should().Be("transfer-1");
        using var body = JsonDocument.Parse(handler.LastBody!);
        body.RootElement.GetProperty("authorization_id").GetString().Should().Be("auth-1");
        body.RootElement.GetProperty("description").GetString()!.Length.Should().BeLessThanOrEqualTo(15);
    }

    [Fact]
    public async Task GetTransfer_ReadsTheTransferWithItsExactStatusAndFailure()
    {
        var handler = new RecordingHandler("""
            {"transfer":{"id":"transfer-1","authorization_id":"auth-1","account_id":"account-1","type":"debit","amount":"42.50",
             "status":"returned","failure_reason":{"failure_code":"R01","description":"Insufficient funds"}}}
            """);
        var client = new PlaidHttpClient(new HttpClient(handler));

        var observed = await client.GetTransferAsync(SandboxCredentials, "transfer-1");

        observed.Should().Be(new PlaidTransferObservation(
            "transfer-1", "returned", "auth-1", "account-1", "debit", 42.50m, "R01", "Insufficient funds"));
        handler.LastUri!.AbsoluteUri.Should().Be("https://sandbox.plaid.com/transfer/get");
        using var body = JsonDocument.Parse(handler.LastBody!);
        body.RootElement.EnumerateObject().Select(property => property.Name).Should().BeEquivalentTo("client_id", "secret", "transfer_id");
    }

    [Theory]
    [InlineData("""{"transfer":{"id":"transfer-2","status":"posted"}}""")]
    [InlineData("""{"transfer":{"id":"transfer-1"}}""")]
    [InlineData("""{"transfer":{"id":"transfer-1","status":"posted","amount":"lots"}}""")]
    [InlineData("{}")]
    public async Task GetTransfer_RefusesAnUnusableAnswer(string response)
    {
        var client = new PlaidHttpClient(new HttpClient(new RecordingHandler(response)));

        var act = () => client.GetTransferAsync(SandboxCredentials, "transfer-1");

        await act.Should().ThrowAsync<InvalidDataException>();
    }

    [Fact]
    public async Task GetTransferByAuthorization_SendsOnlyThatId_AndRefusesAnotherAuthorizationsTransfer()
    {
        var handler = new RecordingHandler("""{"transfer":{"id":"transfer-7","authorization_id":"auth-1","status":"pending"}}""");
        var client = new PlaidHttpClient(new HttpClient(handler));

        (await client.GetTransferByAuthorizationAsync(SandboxCredentials, "auth-1")).TransferId.Should().Be("transfer-7");
        using var body = JsonDocument.Parse(handler.LastBody!);
        body.RootElement.EnumerateObject().Select(property => property.Name).Should().BeEquivalentTo("client_id", "secret", "authorization_id");
        var other = () => client.GetTransferByAuthorizationAsync(SandboxCredentials, "auth-2");
        await other.Should().ThrowAsync<InvalidDataException>();
    }

    [Fact]
    public async Task GetTransfer_PlaidsDocumentedNotFoundAnswer_IsReportedAsNotFound()
    {
        var client = new PlaidHttpClient(new HttpClient(new RecordingHandler(
            """{"error_type":"INVALID_REQUEST","error_code":"NOT_FOUND","error_message":"not found"}""", HttpStatusCode.NotFound)));

        var byAuthorization = () => client.GetTransferByAuthorizationAsync(SandboxCredentials, "auth-1");
        var byId = () => client.GetTransferAsync(SandboxCredentials, "transfer-1");

        await byAuthorization.Should().ThrowAsync<PlaidTransferNotFoundException>();
        await byId.Should().ThrowAsync<PlaidTransferNotFoundException>();
    }

    [Theory]
    [InlineData(404, "<html>not found</html>")]
    [InlineData(404, "")]
    [InlineData(404, """{"error_code":"NO_LONGER_AVAILABLE"}""")]
    [InlineData(400, """{"error_code":"NOT_FOUND"}""")]
    [InlineData(401, """{"error_code":"UNAUTHORIZED"}""")]
    [InlineData(429, """{"error_code":"RATE_LIMIT"}""")]
    [InlineData(500, """{"error_code":"NOT_FOUND"}""")]
    public async Task GetTransferByAuthorization_AnyOtherFailure_IsNotReportedAsNotFound(int status, string response)
    {
        var client = new PlaidHttpClient(new HttpClient(new RecordingHandler(response, (HttpStatusCode)status)));

        var act = () => client.GetTransferByAuthorizationAsync(SandboxCredentials, "auth-1");

        await act.Should().ThrowExactlyAsync<HttpRequestException>();
    }

    private static PlaidTransferRequest Request(Guid paymentId, string requestedBy = "operator")
        => new("item-1", "plaid-account-1", paymentId, Guid.NewGuid(), 42m, "USD", "credit", "ccd", requestedBy);

    private sealed class RecordingHandler(string responseJson, HttpStatusCode status = HttpStatusCode.OK) : HttpMessageHandler
    {
        public Uri? LastUri { get; private set; }
        public string? LastBody { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            LastUri = request.RequestUri;
            LastBody = request.Content is null ? null : await request.Content.ReadAsStringAsync(cancellationToken);
            return new HttpResponseMessage(status)
            {
                Content = new StringContent(responseJson, Encoding.UTF8, "application/json")
            };
        }
    }
}
