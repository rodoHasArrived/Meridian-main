using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using FluentAssertions;
using Meridian.Contracts.Plaid;
using Meridian.Infrastructure.Adapters.Plaid;
using Xunit;

namespace Meridian.Tests.Infrastructure.Providers;

public sealed class PlaidHttpClientTransactionSyncTests
{
    private const string Page = """
        {
            "added": [{
                "transaction_id": "Txn1", "account_id": "AcctA", "date": "2026-12-01",
                "authorized_date": "2026-11-30", "amount": -15.625, "iso_currency_code": "KWD",
                "name": "Refund", "pending": false
            }],
            "modified": [],
            "removed": [{"account_id": "Accta", "transaction_id": "txn1"}],
            "next_cursor": "page-2",
            "has_more": true,
            "request_id": "request-1"
        }
        """;

    [Fact]
    public async Task SyncTransactionsAsync_PreservesSourceDatesUnitsAndCaseSensitiveRemovalScope()
    {
        var result = await ReadAsync(Page);
        result.Added.Should().ContainSingle().Which.Should().Be(new PlaidTransactionDto(
            "Txn1", "AcctA", new DateOnly(2026, 12, 1), new DateOnly(2026, 11, 30),
            -15.625m, "KWD", "Refund", null, null, null, false, null));
        result.Removed.Should().Equal(new PlaidRemovedTransactionDto("txn1", "Accta"));
        result.RemovedTransactionIds.Should().Equal("txn1");
        result.HasMore.Should().BeTrue();
        result.NextCursor.Should().Be("page-2");
    }

    [Theory]
    [InlineData("added")]
    [InlineData("modified")]
    [InlineData("removed")]
    [InlineData("next_cursor")]
    [InlineData("has_more")]
    public async Task SyncTransactionsAsync_RefusesIncompletePage(string field)
    {
        var page = JsonNode.Parse(Page)!.AsObject();
        page.Remove(field);
        var act = () => ReadAsync(page.ToJsonString());
        await act.Should().ThrowAsync<InvalidDataException>();
    }

    [Theory]
    [InlineData("transaction_id", null)]
    [InlineData("account_id", null)]
    [InlineData("amount", null)]
    [InlineData("pending", null)]
    [InlineData("date", "02/03/2026")]
    [InlineData("authorized_date", "yesterday")]
    [InlineData("iso_currency_code", null)]
    [InlineData("iso_currency_code", "XXX")]
    [InlineData("iso_currency_code", "GBp")]
    [InlineData("iso_currency_code", "ZAr")]
    [InlineData("unofficial_currency_code", "BTC")]
    public async Task SyncTransactionsAsync_RefusesAmbiguousTransactionEvidence(string field, string? replacement)
    {
        var page = JsonNode.Parse(Page)!;
        var row = page["added"]![0]!.AsObject();
        if (replacement is null)
            row.Remove(field);
        else
            row[field] = replacement;

        var act = () => ReadAsync(page.ToJsonString());
        await act.Should().ThrowAsync<InvalidDataException>();
    }

    [Fact]
    public async Task SyncTransactionsAsync_RefusesRemovalWithoutAccount()
    {
        var page = JsonNode.Parse(Page)!;
        page["removed"]![0]!.AsObject().Remove("account_id");
        var act = () => ReadAsync(page.ToJsonString());
        await act.Should().ThrowAsync<InvalidDataException>();
    }

    [Fact]
    public async Task SyncTransactionsAsync_AllowsExplicitEmptyInitialCursorOnlyForEmptyPage()
    {
        const string json = """{"added":[],"modified":[],"removed":[],"next_cursor":"","has_more":false}""";
        var initial = await ReadAsync(json);
        initial.NextCursor.Should().BeEmpty();
        var act = () => ReadAsync(json, "previous-checkpoint");
        await act.Should().ThrowAsync<InvalidDataException>();
    }

    [Fact]
    public async Task ReviewRead_QuarantinesInvalidRowAndPreservesPendingLink()
    {
        var json = JsonNode.Parse(Page)!;
        var rows = json["added"]!.AsArray();
        rows[0]!["pending_transaction_id"] = "pending";
        var broken = rows[0]!.DeepClone();
        broken["amount"] = 0.0000001m;
        rows.Add(broken);
        using var transport = new HttpClient(new ResponseHandler(json.ToJsonString()));
        var page = await new PlaidHttpClient(transport).ReadForReviewAsync(
            new("synthetic", "synthetic", PlaidEnvironmentDto.Sandbox), "synthetic", null, default);
        page.Added.Should().ContainSingle().Which.PendingTransactionId.Should().Be("pending");
        page.InvalidRecords.Should().ContainSingle().Which.IssueCode.Should().Be("unrepresentable-amount");
        await Assert.ThrowsAsync<InvalidDataException>(() => ReadAsync(json.ToJsonString()));
    }

    [Fact]
    public async Task ReviewRead_PenceTransaction_IsQuarantinedInsteadOfReadAsPounds()
    {
        var json = JsonNode.Parse(Page)!;
        json["added"]![0]!["iso_currency_code"] = "GBp";
        json["added"]![0]!["amount"] = 250m;
        using var transport = new HttpClient(new ResponseHandler(json.ToJsonString()));

        var page = await new PlaidHttpClient(transport).ReadForReviewAsync(
            new("synthetic", "synthetic", PlaidEnvironmentDto.Sandbox), "synthetic", null, default);

        page.Added.Should().BeEmpty();
        var invalid = page.InvalidRecords.Should().ContainSingle().Subject;
        (invalid.IssueCode, invalid.Currency).Should().Be(("unsupported-currency", "GBp"));
    }

    [Theory]
    [InlineData(400, "TRANSACTIONS_SYNC_MUTATION_DURING_PAGINATION", PlaidFailureKind.PaginationMutation)]
    [InlineData(400, "ITEM_LOGIN_REQUIRED", PlaidFailureKind.ConsentRequired)]
    [InlineData(429, "LIMIT", PlaidFailureKind.RateLimited)]
    [InlineData(503, "UNKNOWN", PlaidFailureKind.Transient)]
    public async Task ProviderFailures_AreSafeAndActionable(int status, string code, PlaidFailureKind expected)
    {
        using var transport = new HttpClient(new ResponseHandler(
            $$"""{"error_code":"{{code}}","error_message":"private-test-value"}""", (HttpStatusCode)status));
        var failure = await Assert.ThrowsAsync<PlaidProviderException>(() => new PlaidHttpClient(transport)
            .SyncTransactionsAsync(new("synthetic", "synthetic", PlaidEnvironmentDto.Sandbox), "synthetic", null));
        failure.Kind.Should().Be(expected);
        failure.ToString().Should().NotContain("private-test-value");
    }

    private static async Task<PlaidTransactionsSyncResult> ReadAsync(string json, string? cursor = null)
    {
        using var transport = new HttpClient(new ResponseHandler(json));
        var client = new PlaidHttpClient(transport);
        return await client.SyncTransactionsAsync(
            new PlaidClientCredentials("synthetic-client", "synthetic-secret", PlaidEnvironmentDto.Sandbox),
            "synthetic-item-token", cursor);
    }

    private sealed class ResponseHandler(string json, HttpStatusCode status = HttpStatusCode.OK) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(new HttpResponseMessage(status)
            {
                Content = new StringContent(json, Encoding.UTF8, "application/json")
            });
    }
}
