using System.Globalization;
using Meridian.Contracts.Text;

namespace Meridian.FinancialOperations.Reconciliation.Connectors;

/// <summary>
/// How a statement row relates to the activity already retained for the same fund account and
/// external account. Only rows with a source transaction id can be repeats or revisions; amounts,
/// dates and symbols alone never make two rows the same transaction.
/// </summary>
public enum StatementTransactionLineageStatus
{
    /// <summary>The source transaction id has not been retained before.</summary>
    New,

    /// <summary>The id was retained before with the same economics. It adds nothing.</summary>
    Repeat,

    /// <summary>The id was retained before with different economics. The prior values stay retained.</summary>
    Revision,

    /// <summary>The row reverts the id to economics a later delivery had already replaced.</summary>
    MatchesSupersededRevision,

    /// <summary>The row has no source transaction id, so it cannot be matched to retained activity.</summary>
    Unidentified,

    /// <summary>
    /// No source transaction id, and its economics equal a retained row. It may be a repeat or a
    /// legitimately distinct transaction; it is flagged and never removed.
    /// </summary>
    UnidentifiedMatchesPrior,

    /// <summary>The same id appears earlier in this delivery with the same economics.</summary>
    InFileRepeat,

    /// <summary>The same id appears more than once in this delivery with different economics.</summary>
    InFileConflict,

    /// <summary>A position or cash-balance observation. Snapshots are not transactions and have no lineage.</summary>
    Snapshot
}

/// <summary>Revision state of one source transaction across retained deliveries.</summary>
public enum StatementTransactionHistoryStatus
{
    /// <summary>Every retained delivery reported the same economics.</summary>
    Stable,

    /// <summary>Later deliveries changed the economics; the most recent delivery is current.</summary>
    Revised,

    /// <summary>
    /// One delivery reported the id twice with different economics, or the latest delivery went back
    /// to a version an earlier delivery had replaced. Needs a decision; nothing is chosen automatically.
    /// </summary>
    Contested
}

/// <summary>One field whose value differs between the current retained version and the proposed row.</summary>
public sealed record StatementLineageFieldChange(string Field, string? Current, string? Proposed);

/// <summary>Lineage of one row in the delivery being previewed.</summary>
public sealed record StatementTransactionLineageRow(
    int RowIndex,
    StatementRecordKind Kind,
    string Account,
    string? ExternalTransactionId,
    StatementTransactionLineageStatus Status,
    string Symbol,
    string? Currency,
    DateOnly TradeDate,
    decimal Quantity,
    decimal CashAmount,
    decimal? FeesCommission,
    int? CurrentRevision,
    int? RetainedRevisions,
    string? CurrentEvidencePath,
    DateTimeOffset? CurrentRetainedAtUtc,
    IReadOnlyList<StatementLineageFieldChange> Changes,
    IReadOnlyList<string> NonEconomicChanges,
    string Detail);

/// <summary>
/// Per-currency effect of the delivery on retained activity. Currencies are never added together.
/// Missing fees are counted, not treated as zero.
/// </summary>
public sealed record StatementLineageCurrencyEffect(
    string Currency,
    int NewRows,
    decimal NewCash,
    decimal NewFeesKnown,
    int NewRowsWithUnknownFees,
    int RevisedRows,
    decimal RevisionCashDelta,
    decimal RevisionFeesDeltaKnown,
    int RevisedRowsWithUnknownFees,
    int RepeatRows,
    decimal RepeatCashExcluded,
    int UnidentifiedRows,
    decimal UnidentifiedCash,
    int ConflictRows);

/// <summary>Per-instrument quantity effect of the delivery, by external account and symbol.</summary>
public sealed record StatementLineageQuantityEffect(
    string Account,
    string Symbol,
    decimal NewQuantity,
    decimal RevisionQuantityDelta,
    decimal RepeatQuantityExcluded,
    decimal UnidentifiedQuantity);

/// <summary>A retained delivery that shares source transactions with the delivery being previewed.</summary>
public sealed record StatementLineagePriorDelivery(
    string EvidencePath,
    DateTimeOffset RetainedAtUtc,
    string ConnectorId,
    int SharedTransactions,
    int RepeatedTransactions,
    int RevisedTransactions,
    DateOnly? FirstTradeDate,
    DateOnly? LastTradeDate);

/// <summary>
/// Read-only lineage of a statement delivery against retained evidence. Producing it changes no
/// retained evidence, reconciliation run, ledger or position.
/// </summary>
public sealed record StatementTransactionLineageReport(
    string Schema,
    string FundAccountId,
    string ExternalAccountId,
    int PriorDeliveries,
    int PriorIdentifiedTransactions,
    IReadOnlyDictionary<StatementTransactionLineageStatus, int> StatusCounts,
    bool RequiresReview,
    IReadOnlyList<StatementTransactionLineageRow> Rows,
    IReadOnlyList<StatementLineageCurrencyEffect> CurrencyEffects,
    IReadOnlyList<StatementLineageQuantityEffect> QuantityEffects,
    IReadOnlyList<StatementLineagePriorDelivery> OverlappingDeliveries,
    IReadOnlyList<string> Notes)
{
    public const string SchemaId = "meridian.statement-transaction-lineage/v1";
}

/// <summary>One distinct version of a source transaction, in the order deliveries first reported it.</summary>
public sealed record StatementTransactionRevision(
    int Revision,
    bool IsCurrent,
    string FirstEvidencePath,
    DateTimeOffset FirstRetainedAtUtc,
    string LastEvidencePath,
    DateTimeOffset LastRetainedAtUtc,
    int Deliveries,
    StatementCanonicalRecord Record);

/// <summary>Every retained version of one source transaction.</summary>
public sealed record StatementTransactionHistoryEntry(
    string Account,
    string ExternalTransactionId,
    StatementTransactionHistoryStatus Status,
    int CurrentRevision,
    IReadOnlyList<StatementTransactionRevision> Revisions);

/// <summary>Retained transaction history of one fund account and external account.</summary>
public sealed record StatementTransactionHistory(
    string Schema,
    string FundAccountId,
    string ExternalAccountId,
    int Deliveries,
    int UnidentifiedRows,
    IReadOnlyList<StatementTransactionHistoryEntry> Transactions)
{
    public const string SchemaId = "meridian.statement-transaction-history/v1";
}

/// <summary>A retained delivery, as input to lineage.</summary>
public sealed record StatementLineageDelivery(
    string EvidencePath,
    DateTimeOffset RetainedAtUtc,
    string ConnectorId,
    IReadOnlyList<StatementCanonicalRecord> Records);

/// <summary>
/// Builds transaction revision history from retained statement deliveries and classifies a new
/// delivery against it. Identity is the external account plus the source transaction id; the
/// economics are every field that changes what the transaction means (kind, symbol, quantity,
/// price, cash amount, fees, dates, currency, activity type and category, related ids). The
/// description, provider code and allocation references also affect classification and posting.
/// </summary>
public static class StatementTransactionLineage
{
    public static bool IsActivity(StatementRecordKind kind)
        => kind is StatementRecordKind.Transaction or StatementRecordKind.Fee or StatementRecordKind.Dividend;

    public static StatementTransactionHistory BuildHistory(
        string fundAccountId,
        string externalAccountId,
        IEnumerable<StatementLineageDelivery> deliveries)
    {
        var ordered = Order(deliveries);
        var builders = new Dictionary<LineageKey, HistoryBuilder>();
        var unidentified = 0;
        foreach (var delivery in ordered)
        {
            var seenInDelivery = new Dictionary<LineageKey, string>();
            foreach (var record in delivery.Records)
            {
                if (!IsActivity(record.Kind) || !InAccount(record, externalAccountId))
                    continue;
                if (Id(record) is not { } id)
                {
                    unidentified++;
                    continue;
                }

                var key = new LineageKey(Account(record), id);
                var view = FinancialEventIdentity.Revision(record);
                if (!builders.TryGetValue(key, out var builder))
                    builders[key] = builder = new HistoryBuilder(key);
                if (seenInDelivery.TryGetValue(key, out var earlier))
                {
                    if (earlier != view)
                        builder.Contested = true;
                    else
                        continue;
                }

                seenInDelivery[key] = view;
                builder.Observe(view, record, delivery);
            }
        }

        var transactions = builders.Values
            .Select(static builder => builder.Build())
            .OrderBy(static entry => entry.Account, StringComparer.OrdinalIgnoreCase)
            .ThenBy(static entry => entry.ExternalTransactionId, StringComparer.Ordinal)
            .ToArray();
        return new StatementTransactionHistory(
            StatementTransactionHistory.SchemaId,
            fundAccountId.Trim(),
            externalAccountId.Trim(),
            ordered.Count,
            unidentified,
            transactions);
    }

    public static StatementTransactionLineageReport Classify(
        string fundAccountId,
        string externalAccountId,
        IEnumerable<StatementLineageDelivery> priorDeliveries,
        IReadOnlyList<StatementCanonicalRecord> candidate)
    {
        ArgumentNullException.ThrowIfNull(candidate);
        var prior = Order(priorDeliveries);
        var history = BuildHistory(fundAccountId, externalAccountId, prior);
        var byKey = history.Transactions.ToDictionary(
            static entry => new LineageKey(entry.Account.Trim().ToUpperInvariant(), entry.ExternalTransactionId));

        // Economics of every retained row of the account, identified or not, for flagging
        // unidentified rows that look like something already retained.
        var retainedViews = new HashSet<EconomicView>();
        foreach (var record in prior.SelectMany(static delivery => delivery.Records))
        {
            if (IsActivity(record.Kind) && InAccount(record, externalAccountId))
                retainedViews.Add(EconomicView.From(record));
        }

        // Ids repeated inside this delivery: identical repeats are flagged after the first; any
        // disagreement makes every occurrence a conflict, so nothing is chosen for the operator.
        var candidateGroups = candidate
            .Select(static (record, index) => (record, index))
            .Where(pair => IsActivity(pair.record.Kind) && Id(pair.record) is not null)
            .GroupBy(pair => new LineageKey(Account(pair.record), Id(pair.record)!))
            .ToDictionary(static group => group.Key, static group => group.ToArray());

        var rows = new List<StatementTransactionLineageRow>(candidate.Count);
        for (var index = 0; index < candidate.Count; index++)
        {
            var record = candidate[index];
            if (!IsActivity(record.Kind))
            {
                rows.Add(Row(index, record, StatementTransactionLineageStatus.Snapshot, null, [], [],
                    "Position and balance observations are snapshots; they have no transaction lineage."));
                continue;
            }

            if (Id(record) is not { } id)
            {
                rows.Add(retainedViews.Contains(EconomicView.From(record))
                    ? Row(index, record, StatementTransactionLineageStatus.UnidentifiedMatchesPrior, null, [], [],
                        "No source transaction id, and a retained row has the same economics. It may repeat that row or be a distinct transaction; it is not removed.")
                    : Row(index, record, StatementTransactionLineageStatus.Unidentified, null, [], [],
                        "No source transaction id; repeats and revisions cannot be detected for this row."));
                continue;
            }

            var key = new LineageKey(Account(record), id);
            var group = candidateGroups[key];
            if (group.Length > 1)
            {
                var distinct = group.Select(static pair => FinancialEventIdentity.Revision(pair.record)).Distinct().Count();
                if (distinct > 1)
                {
                    rows.Add(Row(index, record, StatementTransactionLineageStatus.InFileConflict, null, [], [],
                        $"Source transaction id '{id}' appears {group.Length} times in this delivery with different economics. None of them is chosen."));
                    continue;
                }

                if (group[0].index != index)
                {
                    rows.Add(Row(index, record, StatementTransactionLineageStatus.InFileRepeat, null, [], [],
                        $"Source transaction id '{id}' already appears in row {group[0].index + 1} of this delivery with the same economics."));
                    continue;
                }
            }

            if (!byKey.TryGetValue(key, out var entry))
            {
                rows.Add(Row(index, record, StatementTransactionLineageStatus.New, null, [], [],
                    "Not retained before for this account."));
                continue;
            }

            var current = entry.Revisions.Single(static revision => revision.IsCurrent);
            var view = FinancialEventIdentity.Revision(record);
            var matching = entry.Revisions.FirstOrDefault(revision => FinancialEventIdentity.Revision(revision.Record) == view);
            var status = matching switch
            {
                null => StatementTransactionLineageStatus.Revision,
                { IsCurrent: true } => StatementTransactionLineageStatus.Repeat,
                _ => StatementTransactionLineageStatus.MatchesSupersededRevision
            };
            var changes = status == StatementTransactionLineageStatus.Repeat ? [] : Diff(current.Record, record);
            var detail = status switch
            {
                StatementTransactionLineageStatus.Repeat =>
                    $"Already retained as revision {current.Revision} of {entry.Revisions.Count}; adds nothing.",
                StatementTransactionLineageStatus.Revision =>
                    $"Changes {changes.Count} field(s) of retained revision {current.Revision}. The retained values stay as evidence; nothing is overwritten or reversed.",
                _ =>
                    $"Equals retained revision {matching!.Revision}, which a later delivery replaced with revision {current.Revision}."
            };
            if (entry.Status == StatementTransactionHistoryStatus.Contested)
                detail += " Retained history for this id is already contested.";

            rows.Add(Row(index, record, status, entry, changes, [], detail, current));
        }

        // Which retained deliveries this one overlaps, by shared source transaction ids.
        var candidateStatus = new Dictionary<LineageKey, StatementTransactionLineageStatus>();
        foreach (var row in rows)
        {
            if (row.ExternalTransactionId is { } rowId
                && row.Status is not (StatementTransactionLineageStatus.Snapshot or StatementTransactionLineageStatus.InFileRepeat))
                candidateStatus.TryAdd(new LineageKey(row.Account.Trim().ToUpperInvariant(), rowId), row.Status);
        }

        var overlapping = new List<StatementLineagePriorDelivery>();
        foreach (var delivery in prior)
        {
            var activity = delivery.Records.Where(record => IsActivity(record.Kind) && InAccount(record, externalAccountId)).ToArray();
            var shared = activity.Where(static record => Id(record) is not null)
                .Select(static record => new LineageKey(Account(record), Id(record)!))
                .Distinct()
                .Where(candidateStatus.ContainsKey)
                .ToArray();
            if (shared.Length == 0)
                continue;
            overlapping.Add(new StatementLineagePriorDelivery(
                delivery.EvidencePath,
                delivery.RetainedAtUtc,
                delivery.ConnectorId,
                shared.Length,
                shared.Count(key => candidateStatus[key] == StatementTransactionLineageStatus.Repeat),
                shared.Count(key => candidateStatus[key] is StatementTransactionLineageStatus.Revision
                    or StatementTransactionLineageStatus.MatchesSupersededRevision),
                activity.Min(static record => record.TradeDate),
                activity.Max(static record => record.TradeDate)));
        }

        var counts = Enum.GetValues<StatementTransactionLineageStatus>()
            .ToDictionary(status => status, status => rows.Count(row => row.Status == status));
        var requiresReview = counts[StatementTransactionLineageStatus.Revision] > 0
            || counts[StatementTransactionLineageStatus.MatchesSupersededRevision] > 0
            || counts[StatementTransactionLineageStatus.InFileConflict] > 0
            || counts[StatementTransactionLineageStatus.UnidentifiedMatchesPrior] > 0;
        var notes = new List<string>
        {
            "Preview only: no evidence, reconciliation run, ledger entry or position was changed.",
            "Identity is the external account plus the source transaction id. Rows without an id are never treated as repeats.",
            "Amounts are per currency and are never added across currencies."
        };
        if (rows.Any(static row => row.Status is StatementTransactionLineageStatus.Revision or StatementTransactionLineageStatus.MatchesSupersededRevision))
            notes.Add("Revisions are reported as differences against the current retained version. They are not applied, reversed or rebooked here.");

        return new StatementTransactionLineageReport(
            StatementTransactionLineageReport.SchemaId,
            fundAccountId.Trim(),
            externalAccountId.Trim(),
            prior.Count,
            history.Transactions.Count,
            counts,
            requiresReview,
            rows,
            CurrencyEffects(rows, candidate, byKey),
            QuantityEffects(rows, candidate, byKey),
            overlapping,
            notes);
    }

    private static IReadOnlyList<StatementLineageCurrencyEffect> CurrencyEffects(
        IReadOnlyList<StatementTransactionLineageRow> rows,
        IReadOnlyList<StatementCanonicalRecord> candidate,
        IReadOnlyDictionary<LineageKey, StatementTransactionHistoryEntry> byKey)
    {
        var effects = new SortedDictionary<string, CurrencyAccumulator>(StringComparer.Ordinal);
        CurrencyAccumulator For(string? currency)
        {
            var code = CurrencyLabel(currency);
            if (!effects.TryGetValue(code, out var accumulator))
                effects[code] = accumulator = new CurrencyAccumulator();
            return accumulator;
        }

        foreach (var row in rows)
        {
            var record = candidate[row.RowIndex];
            switch (row.Status)
            {
                case StatementTransactionLineageStatus.New:
                    {
                        var effect = For(record.Currency);
                        effect.NewRows++;
                        effect.NewCash += record.CashMovement;
                        if (record.FeesCommission is { } fees)
                            effect.NewFees += fees;
                        else
                            effect.NewUnknownFees++;
                        break;
                    }
                case StatementTransactionLineageStatus.Revision or StatementTransactionLineageStatus.MatchesSupersededRevision:
                    {
                        var current = Current(byKey, record);
                        if (!string.Equals(CurrencyLabel(current.Currency), CurrencyLabel(record.Currency), StringComparison.Ordinal))
                        {
                            // A currency change is a removal in one currency and an addition in another,
                            // not a delta of mixed units.
                            var removed = For(current.Currency);
                            removed.RevisedRows++;
                            removed.RevisionCash -= current.CashMovement;
                            if (current.FeesCommission is { } removedFees)
                                removed.RevisionFees -= removedFees;
                            else
                                removed.RevisionUnknownFees++;
                            var added = For(record.Currency);
                            added.RevisedRows++;
                            added.RevisionCash += record.CashMovement;
                            if (record.FeesCommission is { } addedFees)
                                added.RevisionFees += addedFees;
                            else
                                added.RevisionUnknownFees++;
                        }
                        else
                        {
                            var effect = For(record.Currency);
                            effect.RevisedRows++;
                            effect.RevisionCash += record.CashMovement - current.CashMovement;
                            AddFeeDelta(effect, record.FeesCommission, current.FeesCommission);
                        }

                        break;
                    }
                case StatementTransactionLineageStatus.Repeat or StatementTransactionLineageStatus.InFileRepeat:
                    {
                        var effect = For(record.Currency);
                        effect.RepeatRows++;
                        effect.RepeatCash += record.CashMovement;
                        break;
                    }
                case StatementTransactionLineageStatus.Unidentified or StatementTransactionLineageStatus.UnidentifiedMatchesPrior:
                    {
                        var effect = For(record.Currency);
                        effect.UnidentifiedRows++;
                        effect.UnidentifiedCash += record.CashMovement;
                        break;
                    }
                case StatementTransactionLineageStatus.InFileConflict:
                    For(record.Currency).ConflictRows++;
                    break;
            }
        }

        return effects.Select(static pair => new StatementLineageCurrencyEffect(
                pair.Key, pair.Value.NewRows, pair.Value.NewCash, pair.Value.NewFees, pair.Value.NewUnknownFees,
                pair.Value.RevisedRows, pair.Value.RevisionCash, pair.Value.RevisionFees, pair.Value.RevisionUnknownFees,
                pair.Value.RepeatRows, pair.Value.RepeatCash, pair.Value.UnidentifiedRows, pair.Value.UnidentifiedCash,
                pair.Value.ConflictRows))
            .ToArray();

        static void AddFeeDelta(CurrencyAccumulator effect, decimal? proposed, decimal? current)
        {
            if (proposed is { } next && current is { } previous)
                effect.RevisionFees += next - previous;
            else if (proposed is not null || current is not null)
                effect.RevisionUnknownFees++;
        }
    }

    private static IReadOnlyList<StatementLineageQuantityEffect> QuantityEffects(
        IReadOnlyList<StatementTransactionLineageRow> rows,
        IReadOnlyList<StatementCanonicalRecord> candidate,
        IReadOnlyDictionary<LineageKey, StatementTransactionHistoryEntry> byKey)
    {
        var effects = new SortedDictionary<(string Account, string Symbol), decimal[]>(
            Comparer<(string Account, string Symbol)>.Create(static (left, right) =>
            {
                var account = StringComparer.OrdinalIgnoreCase.Compare(left.Account, right.Account);
                return account != 0 ? account : StringComparer.Ordinal.Compare(left.Symbol, right.Symbol);
            }));
        decimal[] For(string account, string symbol)
        {
            var key = (account.Trim(), symbol.Trim());
            if (!effects.TryGetValue(key, out var totals))
                effects[key] = totals = new decimal[4];
            return totals;
        }

        foreach (var row in rows)
        {
            var record = candidate[row.RowIndex];
            switch (row.Status)
            {
                case StatementTransactionLineageStatus.New when HasInstrument(record):
                    For(record.Account, record.Symbol)[0] += record.Quantity;
                    break;
                case StatementTransactionLineageStatus.Revision or StatementTransactionLineageStatus.MatchesSupersededRevision:
                    {
                        var current = Current(byKey, record);
                        if (HasInstrument(current))
                            For(current.Account, current.Symbol)[1] -= current.Quantity;
                        if (HasInstrument(record))
                            For(record.Account, record.Symbol)[1] += record.Quantity;
                        break;
                    }
                case StatementTransactionLineageStatus.Repeat or StatementTransactionLineageStatus.InFileRepeat when HasInstrument(record):
                    For(record.Account, record.Symbol)[2] += record.Quantity;
                    break;
                case StatementTransactionLineageStatus.Unidentified or StatementTransactionLineageStatus.UnidentifiedMatchesPrior when HasInstrument(record):
                    For(record.Account, record.Symbol)[3] += record.Quantity;
                    break;
            }
        }

        return effects
            .Where(static pair => pair.Value.Any(static value => value != 0m))
            .Select(static pair => new StatementLineageQuantityEffect(
                pair.Key.Account, pair.Key.Symbol, pair.Value[0], pair.Value[1], pair.Value[2], pair.Value[3]))
            .ToArray();

        static bool HasInstrument(StatementCanonicalRecord record)
            => !string.IsNullOrWhiteSpace(record.Symbol) && record.Quantity != 0m;
    }

    private static StatementCanonicalRecord Current(
        IReadOnlyDictionary<LineageKey, StatementTransactionHistoryEntry> byKey,
        StatementCanonicalRecord record)
        => byKey[new LineageKey(Account(record), Id(record)!)].Revisions.Single(static revision => revision.IsCurrent).Record;

    private static StatementTransactionLineageRow Row(
        int index,
        StatementCanonicalRecord record,
        StatementTransactionLineageStatus status,
        StatementTransactionHistoryEntry? entry,
        IReadOnlyList<StatementLineageFieldChange> changes,
        IReadOnlyList<string> nonEconomic,
        string detail,
        StatementTransactionRevision? current = null)
        => new(index, record.Kind, record.Account, Id(record), status, record.Symbol, record.Currency, record.TradeDate,
            record.Quantity, record.CashAmount, record.FeesCommission, current?.Revision, entry?.Revisions.Count,
            current?.LastEvidencePath, current?.LastRetainedAtUtc, changes, nonEconomic, detail);

    /// <summary>Field-level differences between the current retained version and a proposed row.</summary>
    public static IReadOnlyList<StatementLineageFieldChange> Diff(StatementCanonicalRecord current, StatementCanonicalRecord proposed)
    {
        var changes = new List<StatementLineageFieldChange>();
        void Compare<T>(string field, T left, T right, Func<T, string?> format)
        {
            if (!EqualityComparer<T>.Default.Equals(left, right))
                changes.Add(new StatementLineageFieldChange(field, format(left), format(right)));
        }

        var a = EconomicView.From(current);
        var b = EconomicView.From(proposed);
        Compare("kind", a.Kind, b.Kind, static value => value.ToString());
        Compare("symbol", a.Symbol, b.Symbol, static value => value);
        Compare("quantity", a.Quantity, b.Quantity, Format);
        Compare("price", a.Price, b.Price, Format);
        Compare("cashAmount", a.CashAmount, b.CashAmount, Format);
        Compare("feesCommission", a.FeesCommission, b.FeesCommission, static value => value is { } fees ? Format(fees) : null);
        Compare("activityType", a.ActivityType, b.ActivityType, static value => value);
        Compare("tradeDate", a.TradeDate, b.TradeDate, static value => value.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
        Compare("settlementDate", a.SettlementDate, b.SettlementDate,
            static value => value?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
        Compare("currency", a.Currency, b.Currency, static value => value);
        Compare("activityCategory", a.ActivityCategory, b.ActivityCategory, static value => value);
        Compare("activitySubtype", a.ActivitySubtype, b.ActivitySubtype, static value => value);
        Compare("relatedTransactionId", a.RelatedTransactionId, b.RelatedTransactionId, static value => value);
        Compare("orderId", a.OrderId, b.OrderId, static value => value);
        Compare("securityId", a.SecurityId, b.SecurityId, static value => value?.ToString("D"));
        Compare("reportedRealizedGain", current.ReportedRealizedGain, proposed.ReportedRealizedGain,
            static value => value is { } gain ? Format(gain) : null);
        Compare("description", current.Description, proposed.Description, static value => value);
        Compare("providerActivityCode", current.ProviderActivityCode, proposed.ProviderActivityCode, static value => value);
        Compare("receiptAllocations", current.ReceiptAllocations, proposed.ReceiptAllocations, static value => value);
        Compare("obligationKey", current.ObligationKey, proposed.ObligationKey, static value => value);
        Compare("projectedCashFlowId", current.ProjectedCashFlowId, proposed.ProjectedCashFlowId, static value => value?.ToString("D"));
        Compare("journalPreview", FinancialEventIdentity.PreviewFingerprint(current.JournalPreview),
            FinancialEventIdentity.PreviewFingerprint(proposed.JournalPreview), static value => value);
        Compare("bankSource", FinancialEventIdentity.BankFingerprint(current), FinancialEventIdentity.BankFingerprint(proposed), static value => value);
        return changes;
    }

    private static List<StatementLineageDelivery> Order(IEnumerable<StatementLineageDelivery> deliveries)
        => deliveries
            .OrderBy(static delivery => delivery.RetainedAtUtc)
            .ThenBy(static delivery => delivery.EvidencePath, StringComparer.Ordinal)
            .ToList();

    private static bool InAccount(StatementCanonicalRecord record, string externalAccountId)
        => string.Equals(record.Account?.Trim(), externalAccountId.Trim(), StringComparison.OrdinalIgnoreCase);

    private static string Account(StatementCanonicalRecord record) => (record.Account ?? string.Empty).Trim().ToUpperInvariant();

    private static string? Id(StatementCanonicalRecord record)
        => string.IsNullOrWhiteSpace(record.ExternalTransactionId) ? null : record.ExternalTransactionId.Trim();

    private static string CurrencyLabel(string? currency)
        => string.IsNullOrWhiteSpace(currency) ? "(unspecified)" : currency.Trim().ToUpperInvariant();


    internal static string Format(decimal value) => value.ToString(CultureInfo.InvariantCulture);

    private readonly record struct LineageKey(string Account, string Id);

    /// <summary>
    /// The fields that give a row its financial meaning. Decimal equality is by value, so 100 and
    /// 100.00 are the same quantity; text is trimmed and codes are case-normalized.
    /// </summary>
    internal sealed record EconomicView(
        StatementRecordKind Kind,
        string Symbol,
        decimal Quantity,
        decimal Price,
        decimal CashAmount,
        decimal? FeesCommission,
        string ActivityType,
        DateOnly TradeDate,
        DateOnly? SettlementDate,
        string? Currency,
        string? ActivityCategory,
        string? ActivitySubtype,
        string? RelatedTransactionId,
        string? OrderId,
        Guid? SecurityId)
    {
        public static EconomicView From(StatementCanonicalRecord record) => new(
            record.Kind,
            (record.Symbol ?? string.Empty).Trim().ToUpperInvariant(),
            record.Quantity,
            record.Price,
            record.CashAmount,
            record.FeesCommission,
            (record.ActivityType ?? string.Empty).Trim().ToUpperInvariant(),
            record.TradeDate,
            record.SettlementDate,
            TextPrimitives.NormalizeOptional(record.Currency)?.ToUpperInvariant(),
            TextPrimitives.NormalizeOptional(record.ActivityCategory),
            TextPrimitives.NormalizeOptional(record.ActivitySubtype),
            TextPrimitives.NormalizeOptional(record.RelatedTransactionId),
            TextPrimitives.NormalizeOptional(record.OrderId),
            record.SecurityId);
    }

    private sealed class HistoryBuilder(LineageKey key)
    {
        private readonly List<(string View, StatementCanonicalRecord Record, StatementLineageDelivery First, StatementLineageDelivery Last, int Deliveries)> _versions = [];
        private int _latestVersion = -1;
        private string? _firstAccount;

        public bool Contested { get; set; }

        public void Observe(string view, StatementCanonicalRecord record, StatementLineageDelivery delivery)
        {
            _firstAccount ??= record.Account.Trim();
            var existing = _versions.FindIndex(version => version.View == view);
            if (existing < 0)
            {
                _versions.Add((view, record, delivery, delivery, 1));
                _latestVersion = _versions.Count - 1;
                return;
            }

            var version = _versions[existing];
            _versions[existing] = version with { Last = delivery, Deliveries = version.Deliveries + 1 };
            // The latest delivery speaks for the transaction. Returning to a version a later delivery
            // replaced is not resolved here: the history is contested.
            if (existing != _latestVersion)
                Contested = true;
            _latestVersion = existing;
        }

        public StatementTransactionHistoryEntry Build()
        {
            var revisions = _versions
                .Select((version, index) => new StatementTransactionRevision(
                    index + 1,
                    index == _latestVersion,
                    version.First.EvidencePath,
                    version.First.RetainedAtUtc,
                    version.Last.EvidencePath,
                    version.Last.RetainedAtUtc,
                    version.Deliveries,
                    version.Record))
                .ToArray();
            var status = Contested
                ? StatementTransactionHistoryStatus.Contested
                : revisions.Length > 1 ? StatementTransactionHistoryStatus.Revised : StatementTransactionHistoryStatus.Stable;
            return new StatementTransactionHistoryEntry(_firstAccount ?? key.Account, key.Id, status, _latestVersion + 1, revisions);
        }
    }

    private sealed class CurrencyAccumulator
    {
        public int NewRows;
        public decimal NewCash;
        public decimal NewFees;
        public int NewUnknownFees;
        public int RevisedRows;
        public decimal RevisionCash;
        public decimal RevisionFees;
        public int RevisionUnknownFees;
        public int RepeatRows;
        public decimal RepeatCash;
        public int UnidentifiedRows;
        public decimal UnidentifiedCash;
        public int ConflictRows;
    }
}
