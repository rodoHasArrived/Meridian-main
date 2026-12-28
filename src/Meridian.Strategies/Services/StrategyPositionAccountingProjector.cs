using Meridian.Backtesting.Sdk;
using Meridian.Contracts.SecurityMaster;
using Meridian.Contracts.Workstation;
using Meridian.Ledger;

namespace Meridian.Strategies.Services;

/// <summary>Projects posted native effects and already-applied asset receipts, including zero-cash splits.</summary>
public static class StrategyPositionAccountingProjector
{
    /// <summary>
    /// Projects a journal population of unknown provenance. Every journal is first posted to an
    /// unbound ledger, so an invalid population fails with <see cref="LedgerValidationException"/>.
    /// </summary>
    public static IReadOnlyList<StrategyPositionAccountingEvidence> Project(IReadOnlyList<JournalEntry> journals,
        IReadOnlyList<AssetEventCashFlow> receipts, IChartOfAccounts? chart = null)
    {
        var validation = new Meridian.Ledger.Ledger();
        foreach (var journal in journals)
            validation.Post(journal);
        return ProjectValidated(journals,
            validation.SummarizeAccounts().Select(static summary => (summary.Account, summary.Balance)), receipts, chart);
    }

    /// <summary>
    /// Projects a ledger's journal. A <see cref="Meridian.Ledger.Ledger"/> admits a journal only
    /// through <see cref="Meridian.Ledger.Ledger.Post"/>, which runs the same validation kernel as
    /// the unbound replay in the journal overload (a bound ledger adds policy checks on top), so its
    /// journal is projected without posting it again. Any other <see cref="IReadOnlyLedger"/> takes
    /// the validating overload.
    /// </summary>
    public static IReadOnlyList<StrategyPositionAccountingEvidence> Project(IReadOnlyLedger ledger,
        IReadOnlyList<AssetEventCashFlow> receipts, IChartOfAccounts? chart = null)
    {
        ArgumentNullException.ThrowIfNull(ledger);
        return ledger is Meridian.Ledger.Ledger
            ? ProjectValidated(ledger.Journal, SummarizeAccounts(ledger.Journal), receipts, chart)
            : Project(ledger.Journal, receipts, chart);
    }

    private static IReadOnlyList<StrategyPositionAccountingEvidence> ProjectValidated(IReadOnlyList<JournalEntry> journals,
        IEnumerable<(LedgerAccount Account, decimal Balance)> accountSummaries,
        IReadOnlyList<AssetEventCashFlow> receipts, IChartOfAccounts? chart)
    {
        chart ??= StandardChartOfAccounts.Instance;
        var sourcesByAccount = IndexSources(journals);
        var (receiptsByAccount, receiptsWithoutAccount) = IndexReceipts(receipts);
        var result = new List<StrategyPositionAccountingEvidence>();
        foreach (var summary in accountSummaries)
        {
            if (!chart.TryGetRegistered(summary.Account, out var role)
                || role is not (LedgerAccountRole.Securities or LedgerAccountRole.ShortSecuritiesPayable))
                continue;
            var account = summary.Account;
            var isShort = role == LedgerAccountRole.ShortSecuritiesPayable;
            var sources = sourcesByAccount.TryGetValue(account, out var indexed) ? indexed.Journals : [];
            var effects = sources.Where(journal => !IsValuation(journal)).ToArray();
            var accountReceipts = account.FinancialAccountId is null ? receiptsWithoutAccount
                : receiptsByAccount.TryGetValue(account.FinancialAccountId, out var forAccount) ? forAccount : [];
            var events = accountReceipts.Where(flow => (flow.UnitsImpacted < 0m) == isShort
                && (string.Equals(flow.Symbol, account.Symbol, StringComparison.OrdinalIgnoreCase)
                    || string.Equals(flow.RelatedSymbol, account.Symbol, StringComparison.OrdinalIgnoreCase))).ToArray();
            var quantity = 0m;
            var faceChanges = new List<StrategyFaceChange>();
            string? failure = null;
            var units = new HashSet<SecurityLotUnitKind>();
            var multipliers = new HashSet<decimal>();
            foreach (var journal in effects)
            {
                if (SecurityTradePositionEvidence.TryRead(journal, out var effect, out var problem, chart) && effect is not null)
                {
                    var change = isShort ? -effect.ShortQuantityChange : effect.LongQuantityChange;
                    quantity += change;
                    if (effect.QuantityUnit == SecurityLotUnitKind.FaceValue && change != 0m)
                        faceChanges.Add(new(DateOnly.FromDateTime(journal.Timestamp.UtcDateTime), isShort ? -change : change));
                    units.Add(effect.QuantityUnit);
                    multipliers.Add(effect.Multiplier);
                }
                else if (journal.Metadata.ActivityType?.StartsWith("asset_event_", StringComparison.Ordinal) != true
                    || !events.Any(flow => flow.Timestamp == journal.Timestamp && flow.Symbol == journal.Metadata.Symbol
                        && string.Equals(flow.AccountId, journal.Metadata.FinancialAccountId, StringComparison.OrdinalIgnoreCase)))
                    failure ??= problem ?? "The journal has no supported position effect.";
            }
            foreach (var flow in events)
            {
                if (flow.PositionEvidenceVersion != 1 || flow.QuantityUnit is null || flow.LotMultiplier is null || flow.FunctionalCurrency is null)
                {
                    failure ??= "A processed asset receipt lacks versioned native-unit or currency evidence.";
                    continue;
                }
                units.Add(flow.QuantityUnit.Value);
                multipliers.Add(flow.LotMultiplier.Value);
                var target = string.IsNullOrWhiteSpace(flow.RelatedSymbol) ? flow.Symbol : flow.RelatedSymbol;
                var successor = flow.UnitsImpacted * flow.PositionFactor - flow.FractionalUnits;
                if (string.Equals(flow.Symbol, account.Symbol, StringComparison.OrdinalIgnoreCase))
                    quantity -= flow.UnitsImpacted;
                if (string.Equals(target, account.Symbol, StringComparison.OrdinalIgnoreCase))
                    quantity += successor;
            }
            var currencies = sources.SelectMany(journal => journal.Lines.Where(line => line.Account == account))
                .Select(static line => line.Currency?.FunctionalCurrency).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
            var currency = currencies.Length == 1 ? currencies[0] : null;
            if (units.Count != 1 || multipliers.Count != 1 || multipliers.SingleOrDefault() <= 0m
                || currency is null || events.Any(flow => !string.Equals(flow.FunctionalCurrency, currency, StringComparison.OrdinalIgnoreCase)))
                failure ??= "Native units, multipliers or functional currency are missing or disagree.";
            if (isShort ? quantity > 0m : quantity < 0m)
                failure ??= "The retained position effects have an inconsistent direction.";
            var ids = sources.SelectMany(journal => journal.Lines.Where(line => line.Account == account)
                .Select(line => line.Dimensions?.InstrumentId
                    ?? (string.Equals(line.Account.Symbol, journal.Metadata.Symbol, StringComparison.OrdinalIgnoreCase) ? journal.Metadata.SecurityId : null))).Distinct().ToArray();
            if (ids.Where(static id => id.HasValue).Distinct().Count() > 1)
                failure ??= "Position journals disagree on canonical security identity.";
            var marked = sources.Any(IsValuation);
            result.Add(new(account.Symbol!, account.FinancialAccountId, ids.Length == 1 ? ids[0] : null, isShort,
                failure is null ? quantity : null, marked ? null : summary.Balance,
                units.Count == 1 ? units.Single().ToString() : null, multipliers.Count == 1 ? multipliers.Single() : null,
                currency, failure ?? (marked ? "Valuation journals require canonical historical lot-basis evidence." : null),
                sources.Select(static journal => $"journal:{journal.JournalEntryId:D}")
                    .Concat(events.Select(flow => $"processed-asset:{flow.AccountId}:{flow.Symbol}:{flow.Timestamp:O}:{flow.EventType}")).ToArray())
            {
                FaceChanges = failure is null && events.Length == 0 && faceChanges.Count > 0
                    ? faceChanges.AsReadOnly() : null
            });
        }
        return result;
    }

    /// <summary>
    /// The account balances <see cref="Meridian.Ledger.Ledger.SummarizeAccounts"/> reports after
    /// posting <paramref name="journals"/> in order to an empty ledger: per-account debit and credit
    /// totals accumulated line by line in journal order, accounts in first-posted order, then
    /// stably sorted by type, name, symbol and financial account id. Only the account and its
    /// normal-balance net amount are read by the projection.
    /// </summary>
    private static IEnumerable<(LedgerAccount Account, decimal Balance)> SummarizeAccounts(IReadOnlyList<JournalEntry> journals)
    {
        var totals = new Dictionary<LedgerAccount, (decimal Debits, decimal Credits)>();
        foreach (var journal in journals)
        {
            foreach (var line in journal.Lines)
            {
                totals.TryGetValue(line.Account, out var current);
                totals[line.Account] = (current.Debits + line.Debit, current.Credits + line.Credit);
            }
        }

        return totals
            .Select(static pair => (Account: pair.Key,
                Balance: Meridian.Ledger.Ledger.CalculateNetBalance(pair.Key, pair.Value.Debits, pair.Value.Credits)))
            .OrderBy(static summary => summary.Account.AccountType)
            .ThenBy(static summary => summary.Account.Name, StringComparer.Ordinal)
            .ThenBy(static summary => summary.Account.Symbol, StringComparer.Ordinal)
            .ThenBy(static summary => summary.Account.FinancialAccountId, StringComparer.Ordinal);
    }

    /// <summary>
    /// Groups the journals by each account their lines touch, in journal order, listing a journal
    /// once per account however many of its lines post there. This is the population the
    /// per-account filter <c>journals.Where(j => j.Lines.Any(l => l.Account == account))</c> selects,
    /// read in one pass instead of once per position account. Keys use <see cref="LedgerAccount"/>
    /// equality, the same equality as that filter's <c>==</c>.
    /// </summary>
    private static Dictionary<LedgerAccount, AccountSources> IndexSources(IReadOnlyList<JournalEntry> journals)
    {
        var index = new Dictionary<LedgerAccount, AccountSources>();
        for (var position = 0; position < journals.Count; position++)
        {
            var journal = journals[position];
            foreach (var line in journal.Lines)
            {
                if (!index.TryGetValue(line.Account, out var sources))
                {
                    sources = new AccountSources();
                    index[line.Account] = sources;
                }

                if (sources.LastPosition == position)
                    continue;
                sources.LastPosition = position;
                sources.Journals.Add(journal);
            }
        }

        return index;
    }

    /// <summary>
    /// Groups receipts by account id, case-insensitively and in receipt order, matching the
    /// <c>string.Equals(flow.AccountId, account.FinancialAccountId, OrdinalIgnoreCase)</c> test.
    /// Receipts without an account id match only accounts without one, so they are kept apart.
    /// </summary>
    private static (Dictionary<string, List<AssetEventCashFlow>> ByAccount, List<AssetEventCashFlow> WithoutAccount)
        IndexReceipts(IReadOnlyList<AssetEventCashFlow> receipts)
    {
        var byAccount = new Dictionary<string, List<AssetEventCashFlow>>(StringComparer.OrdinalIgnoreCase);
        var withoutAccount = new List<AssetEventCashFlow>();
        foreach (var flow in receipts)
        {
            if (flow.AccountId is null)
            {
                withoutAccount.Add(flow);
                continue;
            }

            if (!byAccount.TryGetValue(flow.AccountId, out var list))
            {
                list = [];
                byAccount[flow.AccountId] = list;
            }

            list.Add(flow);
        }

        return (byAccount, withoutAccount);
    }

    private sealed class AccountSources
    {
        public List<JournalEntry> Journals { get; } = [];
        public int LastPosition { get; set; } = -1;
    }

    public static bool IsValuation(JournalEntry entry) => entry.Metadata.ActivityType == "fair-value-mark"
        || entry.Metadata.Tags?.Keys.Any(static key => key.StartsWith("valuation.", StringComparison.OrdinalIgnoreCase)) == true;
}
