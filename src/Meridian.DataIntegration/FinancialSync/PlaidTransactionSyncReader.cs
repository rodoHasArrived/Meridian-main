using Meridian.Contracts.FundStructure;
using Meridian.Contracts.Integrations;
using Meridian.Contracts.Plaid;
using Meridian.Core.ReferenceData;

namespace Meridian.DataIntegration.FinancialSync;

/// <summary>Only the original committed cursor survives a provider mutation. Every attempt is independently auditable.</summary>
public sealed class PlaidTransactionSyncReader(IPlaidClient client, TimeProvider? time = null)
{
    private const int PageLimit = 10000;
    private const int RetryLimit = 3;

    public async Task ReadAsync(PlaidClientCredentials credentials, string accessToken, FinancialSyncCheckpoint checkpoint,
        int attempt, Func<FinancialSyncPage, CancellationToken, Task> stage, Func<CancellationToken, Task<int>> restart,
        Func<CancellationToken, Task> renew, CancellationToken ct)
    {
        var budget = RetryLimit;
        while (true)
        {
            var cursor = checkpoint.Cursor;
            var visited = new HashSet<string?>(StringComparer.Ordinal) { cursor };
            try
            {
                for (var ordinal = 1; ordinal <= PageLimit; ordinal++)
                {
                    ct.ThrowIfCancellationRequested();
                    PlaidTransactionsSyncResult page;
                    while (true)
                    {
                        await renew(ct).ConfigureAwait(false);
                        try
                        {
                            page = client is IPlaidFinancialRead review
                                ? await review.ReadForReviewAsync(credentials, accessToken, cursor, ct).ConfigureAwait(false)
                                : await client.SyncTransactionsAsync(credentials, accessToken, cursor, ct).ConfigureAwait(false);
                            break;
                        }
                        catch (Exception ex) when (!ct.IsCancellationRequested && budget > 0 && Retryable(ex))
                        {
                            var delay = (ex as PlaidProviderException)?.RetryAfter ??
                                TimeSpan.FromMilliseconds(250 * (1 << (RetryLimit - budget)));
                            if (delay > TimeSpan.FromSeconds(30))
                                throw;
                            budget--;
                            await Task.Delay(delay > TimeSpan.Zero ? delay : TimeSpan.Zero, time ?? TimeProvider.System, ct).ConfigureAwait(false);
                        }
                    }
                    var records = Normalize(page);
                    if (page.NextCursor == "" && !page.HasMore && ordinal == 1 && cursor is null && records.Count == 0)
                        throw new PlaidProviderException(PlaidFailureKind.Transient);
                    var unchanged = !page.HasMore && page.NextCursor == cursor && records.Count == 0;
                    if (string.IsNullOrWhiteSpace(page.NextCursor) || (!unchanged && !visited.Add(page.NextCursor)))
                        throw new InvalidDataException("A continuation is missing or repeated.");
                    var requestId = page.RequestId is { Length: <= 128 } id && id.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_')
                        ? id : null;
                    await stage(FinancialSyncPage.Create(attempt, ordinal, requestId, page.HasMore, records, page.NextCursor), ct)
                        .ConfigureAwait(false);
                    if (!page.HasMore)
                        return;
                    cursor = page.NextCursor;
                }
                throw new InvalidDataException("The financial stream exceeded the page limit.");
            }
            catch (PlaidProviderException ex) when (ex.Kind == PlaidFailureKind.PaginationMutation && budget > 0)
            {
                budget--;
                attempt = await restart(ct).ConfigureAwait(false);
            }
        }
    }

    public static bool Retryable(Exception ex) => ex switch
    {
        PlaidProviderException provider => provider.Kind is PlaidFailureKind.RateLimited or PlaidFailureKind.Transient,
        HttpRequestException http => http.StatusCode is null || (int)http.StatusCode >= 500,
        TimeoutException or TaskCanceledException => true,
        _ => false
    };

    private static List<FinancialObservation> Normalize(PlaidTransactionsSyncResult page)
    {
        if (page is null || page.Added is null || page.Modified is null || page.Removed is null ||
            page.RemovedTransactionIds is null || page.InvalidRecords is null ||
            page.Removed.Any(r => r is null) || page.InvalidRecords.Any(r => string.IsNullOrWhiteSpace(r.IssueCode)))
            throw new InvalidDataException("An incomplete transaction page cannot be staged.");
        if (page.RemovedTransactionIds.Count != 0 && !page.RemovedTransactionIds.Order(StringComparer.Ordinal)
            .SequenceEqual(page.Removed.Select(r => r.TransactionId).Order(StringComparer.Ordinal), StringComparer.Ordinal))
            throw new InvalidDataException("Removal identities do not match their accounts.");

        var records = new List<FinancialObservation>();
        foreach (var row in page.Added)
            records.Add(NormalizeRow(row, FinancialOperation.Added));
        foreach (var row in page.Modified)
            records.Add(NormalizeRow(row, FinancialOperation.Modified));
        foreach (var row in page.Removed)
            records.Add(new(row.PlaidAccountId, row.TransactionId, FinancialOperation.Removed));
        records.AddRange(page.InvalidRecords);
        return records;
    }

    private static FinancialObservation NormalizeRow(PlaidTransactionDto row, FinancialOperation operation)
    {
        if (row is null)
            throw new InvalidDataException("Missing transaction evidence.");
        var validCurrency = CurrencyCodeCatalog.TryNormalizeRecognized(row.Currency, out var currency);
        var issue = string.IsNullOrWhiteSpace(row.TransactionId) || string.IsNullOrWhiteSpace(row.PlaidAccountId)
            ? "missing-identity" : row.Date == default ? "invalid-date" : !validCurrency ? "unsupported-currency"
            : !BankStatementLineDto.CanRetainAmount(row.Amount) ? "unrepresentable-amount" : null;
        return new(row.PlaidAccountId, row.TransactionId, operation, row.Date, row.AuthorizedDate, row.Amount, currency,
            row.Pending, row.PendingTransactionId, row.MerchantName ?? row.Name, row.TransactionType ?? row.PaymentChannel, issue);
    }
}
