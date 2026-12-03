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

    private static PlaidTransferRequest Request(Guid paymentId, string requestedBy = "operator")
        => new("item-1", "plaid-account-1", paymentId, Guid.NewGuid(), 42m, "USD", "credit", "ccd", requestedBy);

    private sealed class RecordingHandler(string responseJson) : HttpMessageHandler
    {
        public Uri? LastUri { get; private set; }
        public string? LastBody { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            LastUri = request.RequestUri;
            LastBody = request.Content is null ? null : await request.Content.ReadAsStringAsync(cancellationToken);
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(responseJson, Encoding.UTF8, "application/json")
            };
        }
    }
}
