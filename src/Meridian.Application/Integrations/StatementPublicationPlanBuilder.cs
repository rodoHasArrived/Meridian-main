using System.Text.Json;
using Meridian.Contracts.FundStructure;
using Meridian.Contracts.Integrations;
using Meridian.Contracts.Integrity;
using Meridian.FinancialOperations.Reconciliation.Connectors;

namespace Meridian.Application.Integrations;

internal static class StatementPublicationPlanBuilder
{
    public static StatementPublicationPlan Create(StatementAccountScope scope, StatementImportCommitRequest request,
        StatementParseResult source, IReadOnlyDictionary<int, string> excluded, IReadOnlyCollection<int> quarantined)
    {
        var summary = source.BankStatement;
        var original = source.Records;
        if (source.Issues.Any(issue => issue.Code is "CAMT_ENTRY_NO_DATE" or "CAMT_BALANCE_NO_DATE" or "BAI2_NO_ASOF_DATE"))
            throw new InvalidDataException("Resolve all missing bank entry dates before publishing the statement.");
        if (source.HasErrors && quarantined.Count == 0 || original.Count == 0 ||
            original.Any(r => r.Kind == StatementRecordKind.Position ||
                !string.Equals(r.Currency, scope.Currency, StringComparison.OrdinalIgnoreCase)))
            throw new InvalidDataException("A bank statement requires valid cash evidence in the account currency.");

        var observations = original.Where(row => row.Kind == StatementRecordKind.CashBalance).ToArray();
        if (observations.Length > 1)
            throw new InvalidDataException("Choose a single closing observation for the bank statement.");
        var observation = observations.SingleOrDefault();
        var date = summary?.StatementDate ?? observation?.TradeDate ?? request.PeriodEnd;
        var revision = summary?.Revision ?? 1;
        var sourceHash = Sha256Digest.Compute(request.Document.Content.Span);
        var implied = original.Select(row => row.BankSource?.StatementDate).FirstOrDefault(d => d.HasValue) ??
            original.Max(r => r.SettlementDate > r.TradeDate ? r.SettlementDate.Value : r.TradeDate);
        var overrideDate = summary is not null && date != implied ? (DateOnly?)date : null;
        var bank = request.SourceInstitution.Trim();
        var batch = BankStatementLineIdentity.Batch(scope.AccountId, bank, sourceHash, overrideDate,
            source.SelectedStatement?.Selector);
        var rows = new List<StatementPublicationRow>();
        var complete = excluded.Count == 0 && quarantined.Count == 0;
        var lastMovement = original.ToList().FindLastIndex(r => r.Kind != StatementRecordKind.CashBalance);
        // BAI2 status 045 is available cash. It cannot prove the booked ledger close (015).
        var available = source.ConnectorId == "bai2" && observation?.ProviderActivityCode == "045";
        var booked = available ? null : observation?.CashAmount;
        var sourceOrdinal = 0;
        for (var index = 0; index < original.Count; index++)
        {
            var record = original[index];
            var info = record.BankSource;
            // OFX reports ordinals in the original file, including already suppressed duplicates.
            while (source.BankDuplicates.ContainsKey(++sourceOrdinal))
            { }
            var ordinal = info?.RowNumber ?? sourceOrdinal;
            var rowDigest = info?.RowDigest ?? Sha256Digest.ComputeUtf8(JsonSerializer.Serialize(record));
            if (excluded.TryGetValue(index, out var reason))
            {
                rows.Add(new(ordinal, StatementSourceOutcome.Excluded, rowDigest, ExternalId: record.ExternalTransactionId,
                    Reason: reason));
                continue;
            }
            if (record.Kind == StatementRecordKind.CashBalance)
            {
                rows.Add(new(ordinal, StatementSourceOutcome.Balance, rowDigest, Balance: record.CashAmount,
                    IsAvailableBalance: available));
                continue;
            }
            var activity = record.ActivityType;
            var description = record.Description ?? activity;
            var valueDate = record.SettlementDate ?? record.TradeDate;
            var reference = info is null ? record.ExternalTransactionId : info.Reference;
            var lineId = BankStatementLineIdentity.Line(batch, ordinal, record.TradeDate, valueDate,
                record.CashAmount, scope.Currency, activity, reference, description);
            var closing = info is null && index == lastMovement && complete ? booked : info?.RunningBalance;
            var line = new BankStatementLineDto(lineId, batch, scope.AccountId, record.TradeDate, valueDate,
                record.CashAmount, scope.Currency, activity, description, reference, closing,
                info?.Sequence ?? ordinal, revision, date, false);
            rows.Add(new(ordinal, StatementSourceOutcome.Movement, rowDigest, line, record.ExternalTransactionId, info?.Counterparty));
        }

        if (source.BankDuplicates.Count != 0)
        {
            var originals = rows.ToDictionary(row => row.Ordinal);
            foreach (var (ordinal, first) in source.BankDuplicates)
            {
                if (!originals.TryGetValue(first, out var row))
                    throw new InvalidDataException("A duplicate references an unknown statement row.");
                rows.Add(new(ordinal, StatementSourceOutcome.Duplicate, row.RowDigest, ExternalId: row.ExternalId, DuplicateOf: first));
            }
        }
        foreach (var ordinal in quarantined)
            rows.Add(new(ordinal, StatementSourceOutcome.Quarantined,
                Sha256Digest.ComputeUtf8(FormattableString.Invariant($"{sourceHash}|{ordinal}")), Reason: "Mapping rejected"));

        var counts = new FinancialImportCounts(rows.Count, original.Count - excluded.Count, source.BankDuplicates.Count,
            quarantined.Count, excluded.Count);
        var movements = rows.Where(row => row.Line is not null).Select(row => row.Line!.Amount).ToArray();
        if (!StatementPublicationValidation.TryTotal(movements, true, out var inflows) ||
            !StatementPublicationValidation.TryTotal(movements, false, out var outflows))
            throw new InvalidDataException("A statement total cannot be represented exactly.");
        if (summary is not null && (summary.Received != counts.Received || summary.SourceDigest != sourceHash ||
            summary.Accepted != original.Count || summary.Duplicates != counts.Duplicates ||
            summary.Rejected != counts.Quarantined || summary.Currency != scope.Currency ||
            excluded.Count == 0 && (summary.Inflows != inflows || summary.Outflows != outflows)))
            throw new InvalidDataException("Statement controls differ from the reviewed rows.");

        rows.Sort((x, y) => x.Ordinal.CompareTo(y.Ordinal));
        var profile = summary?.ProfileId ?? source.ProfileId ?? source.ConnectorId;
        var plan = new StatementPublicationPlan(scope, bank, batch, date, revision, source.ConnectorId,
            profile, summary?.ProfileVersion ?? 1, summary?.ProfileDigest ??
                Sha256Digest.ComputeUtf8(JsonSerializer.Serialize(new { profile, source.ExecutedMappingFingerprint })),
            sourceHash, summary?.NormalizedDigest ?? Sha256Digest.ComputeUtf8(JsonSerializer.Serialize(rows)),
            request.ReviewId, request.RetryReviewId, counts, rows, inflows, outflows,
            complete ? summary?.ClosingBalance ?? booked : null);
        StatementPublicationValidation.Verify(plan);
        return plan;
    }
}
