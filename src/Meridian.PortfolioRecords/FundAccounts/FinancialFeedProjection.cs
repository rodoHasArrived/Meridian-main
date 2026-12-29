using Meridian.Contracts.FundStructure;
using Meridian.Contracts.Integrations;
using Meridian.Contracts.Integrity;
using Meridian.Storage.FundAccounts;

namespace Meridian.PortfolioRecords.FundAccounts;

/// <summary>Construct feed deliveries under the same lifecycle, precision and sequence rules as manual ingestion.</summary>
public static class FinancialFeedProjection
{
    public static FinancialFeedDelivery? Prepare(AccountSummaryDto account, Guid runId,
        IReadOnlyList<FinancialTransactionRevision> revisions, DateTimeOffset observedAt, string actor, string sourceName)
    {
        AccountOperationRules.EnsureAllowed(account, "ingest-bank-statement", true);
        var final = revisions.Where(r => r.AccountId == account.AccountId).GroupBy(r => r.SourceKey)
            .Select(g => g.MaxBy(r => r.Revision)!).OrderBy(r => r.SourceOrdinal).ToArray();
        var batchId = new Guid(Sha256Digest.ComputeBytesUtf8($"financial-feed:{runId:N}:{account.AccountId:N}")[..16]);
        var lines = new List<BankStatementLineDto>();
        var removed = new List<Guid>();
        foreach (var revision in final)
        {
            var row = revision.Observation;
            if (!row.IsPosted)
            {
                if (row.Operation is FinancialOperation.Removed or FinancialOperation.Superseded || revision.Revision > 1)
                    removed.Add(revision.LineId);
                continue;
            }
            var date = row.BookingDate!.Value;
            // Positive provider amounts represent debits. A pending authorization date is lineage, never the posted cash date.
            lines.Add(new(revision.LineId, batchId, account.AccountId, date, date, -row.ProviderAmount!.Value,
                row.Currency!, row.Kind ?? sourceName + "Transaction", row.Description ?? sourceName, row.TransactionId, null));
        }
        if (lines.Count == 0 && removed.Count == 0)
            return null;
        var through = lines.Count == 0 ? DateOnly.FromDateTime(observedAt.UtcDateTime) : lines.Max(l => l.TransactionDate);
        var request = new IngestBankStatementRequest(batchId, account.AccountId, through, sourceName, null, lines, actor,
            IsBackfill: true, IsTransactionFeed: true, RemovedFeedLineIds: removed);
        FundAccountStatementValidation.Validate(request);
        var batch = new BankStatementBatchDto(batchId, account.AccountId, through, request.BankName, lines.Count,
            observedAt, actor, request.StatementRevision, true, FundAccountStatementValidation.FeedReceipt(request));
        return new(batch, FundAccountStatementValidation.RetainAuthority(request));
    }
}
