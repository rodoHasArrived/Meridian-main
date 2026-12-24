using Meridian.Contracts.Accounting.Lots;
using Meridian.Contracts.Workstation;
using Meridian.Execution.Sdk;
using Meridian.Ledger;
using Meridian.Storage.Ledger;

namespace Meridian.Ui.Shared.Services;

/// <summary>Projects broker and posted-ledger corporate-action operands for the three-way comparison.</summary>
internal static class ThreeWayCorporateActionSources
{
    /// <summary>Ledger action type for a journal that restated lots, whatever cash it also moved.</summary>
    public const string PostedLotAction = "PostedLotAction";

    /// <summary>Ledger action type for a posted non-trade journal that moved the account's cash.</summary>
    public const string PostedCashEntry = "PostedCashEntry";

    // Journals the fill matcher already accounts for, and marks that move no cash or shares.
    private static readonly HashSet<string> ExcludedActivityTypes = new(StringComparer.OrdinalIgnoreCase)
    {
        "trade-fill", "trade-commission", "execution.trade-commission", "fair-value-mark", "portfolio-opening"
    };

    // Brokers put the number of shares held on these rows; it is not a share movement.
    private static readonly HashSet<string> CashOnlyTypes = new(StringComparer.OrdinalIgnoreCase)
    {
        nameof(BrokerageActivitySubtype.CashDividend), nameof(BrokerageActivitySubtype.CapitalGainDistribution),
        nameof(BrokerageActivitySubtype.ReturnOfCapital), nameof(BrokerageActivitySubtype.DividendWithholding)
    };

    public static bool IsCashOnly(string actionType) => CashOnlyTypes.Contains(actionType);

    /// <summary>Broker actions effective in the range; null when the broker history carries no such evidence.</summary>
    public static IReadOnlyList<ThreeWayCorporateActionDto>? FromBroker(
        IReadOnlyList<FundAccountBrokerageCorporateActionDto>? history, DateOnly from, DateOnly to,
        string defaultCurrency, string evidenceReference)
        => history?.Where(action => action.EffectiveDate is { } date && date >= from && date <= to)
            .OrderBy(action => action.EffectiveDate).ThenBy(action => action.EventId, StringComparer.Ordinal)
            .Select(action => new ThreeWayCorporateActionDto("broker:" + action.EventId, action.EventType,
                action.Symbol, action.EffectiveDate!.Value, action.Amount is { } amount && amount != 0m ? amount : null,
                IsCashOnly(action.EventType) ? null : action.Quantity,
                string.IsNullOrWhiteSpace(action.Currency) ? defaultCurrency : action.Currency, evidenceReference)
            {
                BrokerActivityId = action.EventId
            }).ToArray();

    /// <summary>
    /// Posted journals from <paramref name="from"/> that could be the booking of a corporate action. A
    /// reversed journal and its reversal are both left out, so an entry that was taken back never
    /// counts as booked. When the reversal is itself reversed, the original counts again.
    /// </summary>
    public static IReadOnlyList<ThreeWayCorporateActionDto> FromLedger(IReadOnlyList<LedgerJournalEntryRecord> journals,
        string financialAccountId, DateOnly from, string currency, string evidenceReference)
    {
        var reversed = Reversed(journals);
        var result = new List<ThreeWayCorporateActionDto>();
        foreach (var entry in journals.Select(record => record.Entry))
        {
            var metadata = entry.Metadata;
            var date = metadata.EffectiveDate ?? DateOnly.FromDateTime(entry.Timestamp.UtcDateTime);
            if (date < from || reversed.Contains(entry.JournalEntryId)
                || metadata.ActivityType is { } activity && ExcludedActivityTypes.Contains(activity))
                continue;
            var lines = entry.Lines.Where(line => string.Equals(
                line.Account.FinancialAccountId ?? line.Dimensions?.AccountId ?? metadata.FinancialAccountId,
                financialAccountId, StringComparison.OrdinalIgnoreCase)).ToArray();
            var cash = lines.Where(line => ThreeWayFillSources.IsCash(line.Account)).Sum(line => line.Debit - line.Credit);
            var restatesLots = lines.Length > 0
                && metadata.Tags?.ContainsKey(OpenLotSuccessors.JournalFingerprintTag) == true;
            if (cash == 0m && !restatesLots)
                continue;
            var symbols = lines.Select(line => line.Account.Symbol).Append(metadata.Symbol)
                .Where(symbol => !string.IsNullOrWhiteSpace(symbol)).Select(symbol => symbol!)
                .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
            // A lot action can touch several instruments (a merger, a spin-off): one row for each.
            foreach (var symbol in symbols.Length == 0 ? new string?[] { null } : restatesLots ? symbols : symbols[..1])
                result.Add(new("ledger:" + entry.JournalEntryId.ToString("D"), restatesLots ? PostedLotAction : PostedCashEntry,
                    symbol, date, cash == 0m ? null : cash, null, currency, evidenceReference)
                {
                    BrokerActivityId = metadata.Tags is { } tags && tags.TryGetValue("brokerActivityId", out var id)
                        && !string.IsNullOrWhiteSpace(id) ? id : ThreeWayReconciliationSourceReader.ExternalIdentity(entry)
                            ?? metadata.SettlementReference,
                    JournalEntryIds = [entry.JournalEntryId.ToString("D")]
                });
        }
        return result.OrderBy(action => action.EffectiveDate).ThenBy(action => action.ActionKey, StringComparer.Ordinal)
            .ThenBy(action => action.Symbol, StringComparer.Ordinal).ToArray();
    }

    private static HashSet<Guid> Reversed(IReadOnlyList<LedgerJournalEntryRecord> journals)
    {
        var byId = journals.GroupBy(record => record.Entry.JournalEntryId).ToDictionary(group => group.Key, group => group.First().Entry);
        var reversals = new Dictionary<Guid, HashSet<Guid>>();
        var excluded = new HashSet<Guid>();
        foreach (var record in journals)
        {
            var tags = record.Entry.Metadata.Tags;
            var tagged = tags is not null && (tags.TryGetValue(LedgerJournalReversal.ReversalOfTag, out var text)
                || tags.TryGetValue("reversalOfJournalEntryId", out text)) && Guid.TryParse(text, out var id) ? id : (Guid?)null;
            // Governed corrections keep only the source link, which a rebook also has; the amounts decide.
            var target = tagged ?? (record.SourceJournalEntryId is { } source && byId.TryGetValue(source, out var original)
                && Cancels(record.Entry, original) ? source : null);
            if (target is { } value)
            {
                excluded.Add(record.Entry.JournalEntryId);
                if (!reversals.TryGetValue(value, out var sources))
                    reversals[value] = sources = [];
                sources.Add(record.Entry.JournalEntryId);
            }
        }
        // A reversal only counts while it stands. The path guards against entries that name each other.
        excluded.UnionWith(reversals.Keys.Where(id => IsReversed(id, [])).ToArray());
        return excluded;

        bool IsReversed(Guid id, HashSet<Guid> path)
            => path.Add(id) && reversals.TryGetValue(id, out var sources)
                && sources.Any(source => !IsReversed(source, [.. path]));
    }

    private static bool Cancels(JournalEntry correction, JournalEntry original)
        => correction.Lines.Concat(original.Lines).GroupBy(line => line.Account)
            .All(group => group.Sum(line => line.Debit - line.Credit) == 0m);
}
