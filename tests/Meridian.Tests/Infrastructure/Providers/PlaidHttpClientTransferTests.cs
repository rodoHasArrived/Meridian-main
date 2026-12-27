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
