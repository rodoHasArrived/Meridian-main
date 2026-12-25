using System.Net;
using System.Text.Json;
using Meridian.Contracts.Integrations;
using Meridian.Contracts.Plaid;
using Meridian.Core.ReferenceData;

namespace Meridian.Infrastructure.Adapters.Plaid;

public sealed partial class PlaidHttpClient
{
    private static IReadOnlyList<PlaidTransactionDto> Normalize(PlaidTransaction?[] rows, FinancialOperation operation,
        List<FinancialObservation> invalid)
    {
        var accepted = new List<PlaidTransactionDto>();
        foreach (var row in rows)
        {
            try
            {
                accepted.Add(MapTransaction(row));
            }
            catch (InvalidDataException)
            {
                var reason = row switch
                {
                    null => "missing-record",
                    _ when string.IsNullOrWhiteSpace(row.TransactionId) || string.IsNullOrWhiteSpace(row.AccountId) => "missing-identity",
                    { Amount: null } => "missing-amount",
                    { Pending: null } => "missing-posting-status",
                    { Name: null } => "missing-description",
                    _ when row.UnofficialCurrencyCode is not null || !CurrencyCodeCatalog.IsRecognized(row.IsoCurrencyCode) => "unsupported-currency",
                    _ when !ValidDate(row.Date) || (row.AuthorizedDate is not null && !ValidDate(row.AuthorizedDate)) => "invalid-date",
                    _ => "unrepresentable-amount"
                };
                invalid.Add(new(row?.AccountId ?? "", row?.TransactionId ?? "", operation, Currency: row?.IsoCurrencyCode,
                    Pending: row?.Pending, PendingTransactionId: row?.PendingTransactionId, IssueCode: reason));
            }
        }
        return accepted;
    }

    private static bool ValidDate(string date) => DateOnly.TryParseExact(date, "yyyy-MM-dd",
        System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.None, out _);

    private const string TransactionsPath = "/transactions/sync";

    private static async Task<PlaidProviderException> ReadFinancialFailureAsync(HttpResponseMessage response, bool transactions, CancellationToken ct)
    {
        string? code = null;
        try
        {
            using var doc = JsonDocument.Parse(await response.Content.ReadAsByteArrayAsync(ct).ConfigureAwait(false));
            if (doc.RootElement.ValueKind == JsonValueKind.Object && doc.RootElement.TryGetProperty("error_code", out var name)
                && name.ValueKind == JsonValueKind.String)
                code = name.GetString();
        }
        catch (JsonException) { /* Non-JSON gateways are classified by HTTP status. */ }

        var kind = code switch
        {
            "TRANSACTIONS_SYNC_MUTATION_DURING_PAGINATION" => PlaidFailureKind.PaginationMutation,
            "ITEM_LOGIN_REQUIRED" or "INVALID_ACCESS_TOKEN" or "ACCESS_NOT_GRANTED" or "ITEM_NOT_FOUND" => PlaidFailureKind.ConsentRequired,
            "PRODUCT_NOT_READY" or "INSTITUTION_DOWN" or "INSTITUTION_NOT_RESPONDING" => PlaidFailureKind.Transient,
            _ when response.StatusCode is HttpStatusCode.Forbidden or HttpStatusCode.Unauthorized => PlaidFailureKind.ConsentRequired,
            _ when response.StatusCode == HttpStatusCode.TooManyRequests => PlaidFailureKind.RateLimited,
            _ when (int)response.StatusCode >= 500 || response.StatusCode == HttpStatusCode.RequestTimeout => PlaidFailureKind.Transient,
            _ => PlaidFailureKind.Rejected
        };
        var retry = response.Headers.RetryAfter;
        return new(kind, retry?.Delta ?? (retry?.Date - DateTimeOffset.UtcNow))
        {
            // A bank can withhold identity or investments alone. Without transactions the item is no use here.
            ItemAccessLost = code is "ITEM_LOGIN_REQUIRED" or "INVALID_ACCESS_TOKEN" or "ITEM_NOT_FOUND"
                || (transactions && kind == PlaidFailureKind.ConsentRequired)
        };
    }
}
