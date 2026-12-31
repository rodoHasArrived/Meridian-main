using System.Globalization;
using Meridian.Contracts.Integrity;
using Meridian.Contracts.Ledger;
using Meridian.Contracts.Reconciliation;
using Meridian.Contracts.Workstation;
using Meridian.DataIntegration.Reconciliation;
using Meridian.Domain.Reconciliation;
using Meridian.Execution.Services;
using Meridian.FinancialOperations.Reconciliation;
using Meridian.Ledger;
using Meridian.PortfolioRecords.Accounts;
using Meridian.Storage.Ledger;
using Meridian.Strategies.Services;
using Microsoft.Extensions.DependencyInjection;

namespace Meridian.Ui.Shared.Services;

/// <summary>Bounded selected immutable comparisons. Never enumerate imports or resolve the reconciliation workflow.</summary>
internal static class StrategyStatementEvidence
{
    internal sealed record Trade(Guid Fill, string Order, string Attempt, Guid Journal, Guid CashLine,
        decimal Cash, DateOnly Date, DateTimeOffset Created, Guid Security, string Symbol, string Quantity, string Price, string BrokerActivityId, string ReportHash);

    // Keep the single-id API unchanged. Multiple IDs are explicit, bounded and canonicalized
    // for cursor binding; never interpret selection as permission to enumerate account imports.
    internal static bool TrySelectIds(string? single, string? selection, out string[] ids)
    {
        ids = [];
        if (single is not null && selection is not null)
            return false;
        if (single is null && selection is null)
            return true;
        if (selection is { Length: > 515 })
            return false;
        var candidates = single is not null ? new[] { single } : selection!.Split(',');
        if (candidates.Length is < 1 or > 4
            || candidates.Any(id => id.Length is < 1 or > 128
                || id.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('-' or '_' or ':' or '.')))
            || candidates.Distinct(StringComparer.OrdinalIgnoreCase).Count() != candidates.Length)
            return false;
        ids = candidates.Order(StringComparer.Ordinal).ToArray();
        return true;
    }

    /// <summary>Verify selected comparisons without summing competing evidence or exposing a partial selection.</summary>
    internal static async Task<IReadOnlyList<StrategyStatementAllocation>> ReadSelectedAsync(string[] ids,
        Func<string, CancellationToken, Task<IReadOnlyList<StrategyStatementAllocation>>> read, CancellationToken ct)
    {
        if (ids.Length is < 1 or > 4 || !TrySelectIds(null, string.Join(",", ids), out var canonical)
            || !ids.SequenceEqual(canonical, StringComparer.Ordinal))
            return [];
        var before = await Observe().ConfigureAwait(false);
        if (before.Count == 0 || ids.Length == 1)
            return before;
        // A multi-artifact observation is not one database snapshot. Refuse an observed change
        // in any selected comparison before returning the combined read-only evidence.
        var after = await Observe().ConfigureAwait(false);
        return before.SequenceEqual(after) ? before : [];

        async Task<IReadOnlyList<StrategyStatementAllocation>> Observe()
        {
            var rows = new List<StrategyStatementAllocation>();
            var fills = new HashSet<Guid>();
            var journals = new HashSet<Guid>();
            foreach (var id in ids)
            {
                ct.ThrowIfCancellationRequested();
                var selected = await read(id, ct).ConfigureAwait(false);
                if (selected.Count == 0 || selected.Any(row => row.StatementRunId != id
                        || !fills.Add(row.FillId) || !journals.Add(row.JournalId)))
                    return [];
                rows.AddRange(selected.OrderBy(row => row.FillId));
            }
            return rows;
        }
    }

    internal static async Task<(IReadOnlyList<StrategyStatementAllocation> Rows, bool Changed)> ReadDiscoveredAsync(
        Func<CancellationToken, Task<string[]?>> discover,
        Func<string, CancellationToken, Task<IReadOnlyList<StrategyStatementAllocation>>> read, CancellationToken ct)
    {
        var candidates = await discover(ct).ConfigureAwait(false);
        if (candidates is null || candidates.Length == 0)
            return ([], false);
        var rows = await ReadSelectedAsync(candidates, read, ct).ConfigureAwait(false);
        if (rows.Count == 0)
            return ([], false);
        var after = await discover(ct).ConfigureAwait(false);
        return after is not null && candidates.SequenceEqual(after, StringComparer.Ordinal)
            ? (rows, false) : ([], true);
    }

    internal static async Task<string[]?> DiscoverAsync(IServiceProvider services, ILedgerJournalStore ledger,
        LedgerBookRecord book, IReadOnlyList<StrategyCommissionEvidence> commissions, CancellationToken ct)
    {
        if (commissions.Select(c => c.PeriodId).Distinct().ToArray() is not [var periodId]
            || await ledger.GetPeriodAsync(periodId, ct).ConfigureAwait(false) is not { } period
            || period.LedgerBookId != book.LedgerBookId || period.StartDate == default || period.StartDate > period.EndDate
            || services.GetService<ICanonicalStatementStore>() is not JsonCanonicalStatementStore store)
            return null;
        var scope = new StatementAccountingScope(book.FundProfileId, book.LedgerBookId, periodId, period.EndDate);
        var ids = await store.DiscoverScopedImportIdsAsync(book.FundStructureNodeId.ToString("D"), scope, ct).ConfigureAwait(false);
        return ids?.ToArray();
    }

    internal static async Task<IReadOnlyList<StrategyStatementAllocation>> ReadAsync(IServiceProvider services,
        ILedgerJournalStore ledger, StrategyRunReadScope scope, LedgerBookRecord book, string id,
        List<StrategyAttemptEvidence> page, JournalOrder[] admitted, ExecutionAttemptSnapshot snapshot,
        IReadOnlyList<StrategyCommissionEvidence> commissions, IReadOnlyList<LedgerExecutionPosting> postings, CancellationToken ct)
    {
        try
        {
            var accountId = book.FundStructureNodeId;
            if (scope.TenantId is null || scope.CompanyId is null || book.AccountingBasis != AccountingBasisKindDto.Primary
                || book.BaseCurrency != "USD" || services.GetService<IAccountQueryService>() is not { } accounts
                || await accounts.GetAccountAsync(accountId, ct).ConfigureAwait(false) is not { IsActive: true, FundId: { } fund } account
                || account.AccountId != accountId || fund == Guid.Empty || fund.ToString("D") != book.FundProfileId)
                return [];

            var periodId = commissions.Select(c => c.PeriodId).Distinct().Single();
            var period = await ledger.GetPeriodAsync(periodId, ct).ConfigureAwait(false);
            if (period is null || period.PeriodId != periodId || period.LedgerBookId != book.LedgerBookId
                || period.StartDate == default || period.StartDate > period.EndDate)
                return [];
            var trades = Trades(page, admitted, commissions, postings).ToArray();
            if (trades.Length == 0 || !UniqueActivities(trades, snapshot, ct))
                return [];
            var binding = new StatementAccountingScope(book.FundProfileId, book.LedgerBookId, periodId, period.EndDate);
            bool Authorized(CanonicalStatementImport import) =>
                import.ImportId == id && import.AccountingScope == binding && import.FundAccountId == accountId.ToString("D")
                && import.StatementPeriodStart == period.StartDate && import.StatementPeriodEnd == period.EndDate
                && import.StatementDate == period.EndDate && import.NormalizedRowCount is > 0 and <= 10000
                && !string.IsNullOrWhiteSpace(import.SourceInstitution) && !string.IsNullOrWhiteSpace(import.ExternalAccountId)
                && StatementReconciliationIntakeAuthority.SourceMatchesAccount(new(scope.TenantId, scope.CompanyId,
                    import.FundAccountId, import.ExternalAccountId, import.SourceInstitution, period.StartDate, period.EndDate, binding), account);

            if (services.GetService<ICanonicalStatementStore>() is not JsonCanonicalStatementStore store
                || await store.GetVerifiedImportAsync(id, Authorized, ct).ConfigureAwait(false) is not { } canonical
                || services.GetService<IStatementRunRecoveryRepository>() is not FileStatementRunRecoveryRepository recovery
                || await recovery.GetBoundedAsync(id, 256 * 1024, ct).ConfigureAwait(false) is not { } checkpoint
                || services.GetService<IStatementRunMatchArtifactStore>() is not FileStatementRunMatchArtifactStore matches
                || await matches.GetBoundedAsync(id, 16 * 1024 * 1024, ct).ConfigureAwait(false) is not { } artifact)
                return [];

            var result = Project(accountId, binding, trades, canonical, checkpoint, artifact,
                (services.GetService<TimeProvider>() ?? TimeProvider.System).GetUtcNow(), ct);
            if (result.Count == 0 || await ledger.GetPeriodAsync(periodId, ct).ConfigureAwait(false) != period
                || await recovery.GetBoundedAsync(id, 256 * 1024, ct).ConfigureAwait(false) != checkpoint)
                return [];
            return result;
        }
        catch (Exception) when (!ct.IsCancellationRequested)
        {
            // A missing, inaccessible or invalid statement leaves the independent posting evidence intact.
            return [];
        }
    }

    // Ambiguity elsewhere in the retained account remains relevant even outside the selected page.
    private static bool UniqueActivities(Trade[] trades, ExecutionAttemptSnapshot snapshot, CancellationToken ct)
    {
        var byActivity = trades.ToDictionary(t => t.BrokerActivityId, StringComparer.OrdinalIgnoreCase);
        foreach (var order in snapshot.Attempts)
        {
            foreach (var item in order.Events)
            {
                ct.ThrowIfCancellationRequested();
                if (item.Report?.BrokerActivityId is { } key && byActivity.TryGetValue(key.Trim(), out var trade)
                    && (order.OrderId != trade.Order || order.AttemptId != trade.Attempt
                        || order.Scope != "local-paper:paper" || key != trade.BrokerActivityId
                        || PaperSessionFillRecord.ComputeCanonicalHash(item.Report) != trade.ReportHash))
                    return false;
            }
        }
        return true;
    }

    // Receipt verification has already rejected reversals, rebooks, mixed accounts and inconsistent cash.
    // Also require the admitted report and the independent handoff origin, including after WAL compaction.
    private static IEnumerable<Trade> Trades(List<StrategyAttemptEvidence> page, JournalOrder[] admitted,
        IReadOnlyList<StrategyCommissionEvidence> commissions, IReadOnlyList<LedgerExecutionPosting> postings)
    {
        var byId = postings.ToDictionary(p => p.Record.Entry.JournalEntryId);
        var receipts = commissions.ToDictionary(c => c.FillId);
        for (var i = 0; i < page.Count; i++)
        {
            var order = admitted[i];
            foreach (var fill in page[i].Fills)
            {
                if (fill.FillId is not { } id || fill.CurrentHandoff is not { } proof || !receipts.TryGetValue(id, out var c)
                    || c.BookId != proof.BookId || c.PeriodId != proof.PeriodId || c.Handoff == "Publisher conflict"
                    || !byId.TryGetValue(c.TradeJournalId, out var posting) || posting.ReversedBy.HasValue
                    || order.Events.SingleOrDefault(e => e.EventId == fill.EventId)?.Report is not { } report)
                    continue;
                var record = posting.Record;
                var entry = record.Entry;
                var m = entry.Metadata;
                if (record.SourceJournalEntryId.HasValue || record.PostingKind != LedgerPostingKindDto.Originating
                    || m.EffectiveDate is not { } date || m.Tags is not { } tags || m.FillId != id
                    || tags.GetValueOrDefault("source.orderId") != order.OrderId
                    || tags.GetValueOrDefault("source.attemptId") != order.AttemptId
                    || tags.GetValueOrDefault("source.executionScope") != order.Scope
                    || tags.GetValueOrDefault("source.reportHash") != PaperSessionFillRecord.ComputeCanonicalHash(report)
                    || string.IsNullOrWhiteSpace(report.BrokerActivityId) || report.BrokerActivityId != report.BrokerActivityId.Trim()
                    || Guid.TryParse(report.BrokerActivityId, out var activity) && activity == id
                    || tags.TryGetValue("brokerActivityId", out var broker) && broker != report.BrokerActivityId
                    || tags.TryGetValue("fitid", out var fitid) && fitid != report.BrokerActivityId
                    || m.SettlementReference is { } settlement && settlement != report.BrokerActivityId
                    || tags.GetValueOrDefault("externalTransactionId") != id.ToString("D")
                    || (proof.Status == "Acknowledged" ? !proof.ConfirmedJournalIds.Contains(c.TradeJournalId)
                        || c.Handoff is not ("Acknowledged" or "Unknown")
                        : proof.Status != "Pending" || c.OrderId != order.OrderId || c.AttemptId != order.AttemptId
                            || c.Handoff is not ("Pending" or "Failed")))
                    continue;
                var line = entry.Lines.Single(l => l.Account == LedgerAccounts.CashFor(m.FinancialAccountId));
                if (line.EntryId != Guid.Empty && line.Debit != line.Credit && m.SecurityId is { } security
                    && security != Guid.Empty && fill.Price is { } price)
                    yield return new(id, order.OrderId, order.AttemptId!, entry.JournalEntryId, line.EntryId,
                        line.Debit - line.Credit, date, record.CreatedAt, security, order.Symbol, fill.Quantity, price, report.BrokerActivityId,
                        tags["source.reportHash"]);
            }
        }
    }

    internal static IReadOnlyList<StrategyStatementAllocation> Project(Guid account, StatementAccountingScope binding,
        Trade[] trades, BrokerStatementImportResult canonical, StatementRunRecoveryCheckpoint checkpoint,
        StatementRunMatchArtifact artifact, DateTimeOffset now, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var import = canonical.Import;
        if (import.AccountingScope != binding || import.FundAccountId != account.ToString("D")
            || import.ImportedAtUtc == default || checkpoint.UpdatedAtUtc < import.ImportedAtUtc || checkpoint.UpdatedAtUtc > now
            || canonical.Rows.Count != import.NormalizedRowCount || artifact.MatchGroups is not { } groups
            || groups.Count != artifact.MatchCount || artifact.MatchGroupAllocations is not { } allocations
            || allocations.Count != groups.Count || groups.Count + artifact.Breaks.Count > 20000
            || artifact.BankEvidenceDigest != null || artifact.ExecutedTolerancePolicy is not { } policy
            || policy.ComparisonPolicyFingerprint != artifact.SourceComparisonPolicyFingerprint
            || policy.ProfileId != import.ToleranceProfileId || policy.Version <= 0 || policy.EffectiveDate != binding.AsOfDate
            || !Sha256Digest.IsWellFormed(import.SourceFileHash) || !Sha256Digest.IsWellFormed(import.ExecutedMappingFingerprint)
            || !Sha256Digest.FixedEquals(import.ExecutedMappingFingerprint, artifact.SourceComparisonMappingFingerprint)
            || !StatementReconciliationIntakeAuthority.CanCompareSourceRun(artifact)
            || artifact.SourceComparisonPopulationKinds?.Contains("Transaction", StringComparer.OrdinalIgnoreCase) != true
            || !StatementReconciliationIntakeAuthority.HasVerifiedCompletion(checkpoint, canonical, artifact))
            return [];

        var rows = new Dictionary<string, CanonicalStatementRow>(StringComparer.Ordinal);
        HashSet<string> external = new(StringComparer.OrdinalIgnoreCase);
        foreach (var row in canonical.Rows)
        {
            ct.ThrowIfCancellationRequested();
            if (row.ImportId != import.ImportId || row.Account != import.ExternalAccountId
                || !rows.TryAdd($"{row.ImportId}:{row.SourceRowNumber}", row)
                || row.ExternalTransactionId is { Length: > 0 } key && !external.Add(key.Trim()))
                return [];
        }

        if (trades.Select(t => t.BrokerActivityId).Distinct(StringComparer.OrdinalIgnoreCase).Count() != trades.Length)
            return [];
        var journals = trades.ToDictionary(t => t.Journal);
        var results = new List<StrategyStatementAllocation>();
        HashSet<string> sources = [], ledger = [], keys = [];
        HashSet<Guid> used = [];
        foreach (var group in groups)
        {
            ct.ThrowIfCancellationRequested();
            if (string.IsNullOrWhiteSpace(group.MatchGroupId) || !keys.Add(group.MatchGroupId)
                || !allocations.TryGetValue(group.MatchGroupId, out var pair) || pair.Tier != group.MatchTier
                || !pair.RuleIds.SequenceEqual(group.RuleIds)
                || !pair.SourceAllocations.Select(a => a.EvidenceReference).SequenceEqual(group.StatementEvidenceReferences)
                || !pair.LedgerAllocations.Select(a => a.EvidenceReference).SequenceEqual(group.InternalEvidenceReferences)
                || !Unique(pair))
                return [];
            if (group.Kind == "Transaction" && group.MatchTier == "Exact" && group.AmountVariance == 0)
                Add(pair, group.MatchGroupId, null, null);
        }

        var cases = artifact.Cases.ToDictionary(c => c.CaseId);
        foreach (var item in artifact.Breaks)
        {
            ct.ThrowIfCancellationRequested();
            if (item.ImportId != import.ImportId || item.RunId != import.ImportId
                || artifact.CaseMatchEvidence?.GetValueOrDefault(item.BreakId) is not { } pair || !Unique(pair))
                return [];
            if (item.BreakCode == "TRANSACTION_AMOUNT_DIFFERENCE" && pair.SourceAllocations is [var source]
                && item.SourceReference == source.EvidenceReference && cases.TryGetValue($"case:{item.BreakId}", out var linked)
                && linked.ImportId == import.ImportId && pair.LedgerAllocations is [var leg]
                && rows.TryGetValue(item.SourceReference, out var row) && Sha256Digest.IsWellFormed(row.RawChecksum)
                && linked.EvidenceReferences.Contains($"statement-row:{item.SourceReference}")
                && linked.EvidenceReferences.Contains($"statement-hash:{row.RawChecksum}")
                && linked.EvidenceReferences.Contains($"internal-record:{leg.EvidenceReference}"))
                Add(pair, null, item.BreakId, linked.CaseId);
        }
        return results;

        bool Unique(RetainedStatementMatchEvidence pair) =>
            pair.SourceAllocations.All(a => sources.Add(a.EvidenceReference))
            && pair.LedgerAllocations.All(a => ledger.Add(a.EvidenceReference)
                && (a.LedgerOperand is null || used.Add(a.LedgerOperand.JournalId)));

        void Add(RetainedStatementMatchEvidence pair, string? group, string? issue, string? caseId)
        {
            // The journal's externalTransactionId can be an internal fill GUID. In that case the
            // matcher omits it. Independently require the original scoped broker activity on the row.
            if (pair.RuleIds is not [var rule] || pair.BankActivity != null
                || pair.SourceAllocations is not [var source] || pair.LedgerAllocations is not [var leg]
                || source.FxConversion != null || leg.FxConversion != null || source.LedgerOperand != null
                || leg.LedgerOperand is not { NativeCurrency: "USD", CashLineIds: [var line] } operand
                || operand.AccountId != account || operand.BookId != binding.LedgerBookId
                || operand.PeriodId != binding.AccountingPeriodId || !journals.TryGetValue(operand.JournalId, out var trade)
                || trade.CashLine != line || trade.Created > checkpoint.UpdatedAtUtc
                || leg.EvidenceReference != $"internal:journal:{trade.Journal:D}"
                || leg.RecordId != $"internal-txn:{import.ExternalAccountId}:{trade.Journal:D}"
                || source.RecordId != source.EvidenceReference || !rows.TryGetValue(source.EvidenceReference, out var row)
                || row.ExternalTransactionId != trade.BrokerActivityId || source.ExternalTransactionId != row.ExternalTransactionId
                || (rule == "statement-transaction-external-id-v1" ? leg.ExternalTransactionId != trade.BrokerActivityId
                    : rule != "statement-transaction-exact-v1" || group == null || leg.ExternalTransactionId != null)
                || row.Currency != "USD" || leg.Currency != "USD"
                || source.Currency != "USD" || row.CashAmount == 0 || row.RelatedTransactionId != null
                || row.ReceiptAllocations != null || row.ObligationKey != null || row.ProjectedCashFlowId != null
                || row.Components is { Count: > 0 } || row.FeesCommission is not (null or 0m)
                || row.SecurityId.HasValue && row.SecurityId != trade.Security || row.Symbol != trade.Symbol
                || source.Instrument != trade.Symbol || leg.Instrument != trade.Symbol
                || !EqualsAmount(trade.Quantity, row.Quantity) || !EqualsAmount(trade.Price, row.Price)
                || !EqualsAmount(leg.Quantity, row.Quantity) || !EqualsAmount(source.Quantity, row.Quantity)
                || !EqualsAmount(leg.UnitPrice, row.Price) || !EqualsAmount(source.UnitPrice, row.Price)
                || source.SettlementDate != (row.SettlementDate ?? row.TradeDate) || leg.SettlementDate != source.SettlementDate
                || row.TradeDate != trade.Date || trade.Date < import.StatementPeriodStart || trade.Date > import.StatementPeriodEnd
                || source.RecordDate != trade.Date || leg.RecordDate != trade.Date || leg.TransactionType != "trade"
                || !string.Equals(row.ActivityType, "trade", StringComparison.OrdinalIgnoreCase)
                || source.TransactionType != row.ActivityType || !EqualsAmount(source.Amount, row.CashAmount)
                || !EqualsAmount(leg.Amount, trade.Cash) || !EqualsAmount(operand.NativeAmount, trade.Cash))
                return;

            var difference = trade.Cash - row.CashAmount;
            var residual = pair.Residuals.SingleOrDefault(r => r.Measure == "Net amount");
            if (residual is not { Unit: "USD" } || !EqualsAmount(residual.LedgerTotal, trade.Cash)
                || !EqualsAmount(residual.SourceTotal, row.CashAmount) || !EqualsAmount(residual.Residual, -difference)
                || (group != null && (difference != 0 || !EqualsAmount(residual.Tolerance, 0)))
                || issue != null && (pair.Tier != "Candidate" || difference == 0))
                return;
            results.Add(new(import.ImportId, checkpoint.MatchArtifact!.Sha256, checkpoint.UpdatedAtUtc, group,
                source.EvidenceReference, rule, pair.Tier, issue, caseId, binding.LedgerBookId, binding.AccountingPeriodId,
                trade.Journal, trade.Fill, trade.Order, trade.Attempt, "Trade", "USD", leg.Amount!, source.Amount!,
                difference.ToString(CultureInfo.InvariantCulture), residual.Tolerance));
        }
    }

    private static bool EqualsAmount(string? text, decimal expected) =>
        decimal.TryParse(text, NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint,
            CultureInfo.InvariantCulture, out var amount) && amount == expected;
}
