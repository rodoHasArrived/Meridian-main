using Meridian.Contracts.Ledger;
using Meridian.Ledger;
using Meridian.Storage.Ledger;

namespace Meridian.FinancialOperations.PrivateCapital;

public sealed partial class FundUnitRegisterService
{
    /// <summary>
    /// Compares each dealt order and distribution entitlement with the journals that carry its fund
    /// event, and reports what is still unpaid. Only investor equity in the book currency counts as
    /// capital. A journal and the reversal that cancels it are left out.
    /// </summary>
    /// <exception cref="NotSupportedException">No ledger journal store is configured.</exception>
    public async Task<FundUnitLedgerTieOut> TieOutAsync(PrivateCapitalScopeDto scope, string shareClassId, CancellationToken ct = default)
    {
        scope = PrivateCapitalAuthorityRules.NormalizeScope(scope);
        var state = await LoadAsync(scope, shareClassId, null, ct).ConfigureAwait(false);
        var classes = await LoadClassesAsync(scope, ct).ConfigureAwait(false);
        var posted = await ReadPostedAsync(scope, ct).ConfigureAwait(false);
        return Compare(scope, state, classes, posted, DateOnly.MaxValue);
    }

    /// <summary>Every class in the book compared with one reading of the ledger, using only what was effective by a date.</summary>
    internal async Task<(IReadOnlyList<FundUnitLedgerTieOut> Classes, IReadOnlyList<FundUnitRegisterView> Views, decimal? PostedCash)> ReadBookAsync(
        PrivateCapitalScopeDto scope, DateOnly asOf, CancellationToken ct)
    {
        var classes = await LoadClassesAsync(scope, ct).ConfigureAwait(false);
        var posted = await ReadPostedAsync(scope, ct).ConfigureAwait(false);
        var functional = posted.Where(record => EffectiveDate(record) <= asOf).SelectMany(static record => record.Entry.Lines)
            .Where(line => line.Currency is null || Same(line.Currency.FunctionalCurrency, scope.Currency));
        return (classes.Select(state => Compare(scope, state, classes, posted, asOf)).ToArray(),
            classes.Select(state => state.View(asOf)).ToArray(), FundUnitCapitalJournals.PostedCash(functional));
    }

    /// <summary>The basis journals must state to post in this book; a draft on another basis is refused at posting.</summary>
    public async Task<AccountingBasisKindDto> GetAccountingBasisAsync(PrivateCapitalScopeDto scope, CancellationToken ct = default) =>
        journals is null ? throw new NotSupportedException("A configured ledger journal store is needed.")
            : (await journals.GetLedgerBookAsync(scope.LedgerBookId, ct).ConfigureAwait(false) ?? throw new KeyNotFoundException("The ledger book was not found.")).AccountingBasis;

    /// <summary>
    /// Why a journal draft prepared from the register may no longer be submitted, approved or posted;
    /// null when it still says what the register approved. It is checked again at each step because an
    /// activity can be corrected, or its payable paid, while the draft waits.
    /// </summary>
    public async Task<string?> FindDraftConflictAsync(ManualJournalEntryDraftDto draft, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(draft);
        var context = draft.TreasuryContext;
        if (FundUnitCapitalJournals.ParseSource(context?.IdempotencyKey) is not { } source)
            return "This draft's unit register source cannot be read. Reject it and prepare it again from the register.";
        if (journals is null || draft.TenantId is null || draft.CompanyId is null || draft.EntityId is null || draft.LedgerBookId is not { } book)
            return "The unit register or its ledger is unavailable for this draft, so it cannot be verified.";
        var scope = new PrivateCapitalScopeDto(draft.TenantId, draft.CompanyId, draft.EntityId, draft.FundProfileId, book, draft.Currency);
        FundUnitLedgerTieOut tie;
        try
        {
            tie = await TieOutAsync(scope, source.ShareClassId, ct).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is KeyNotFoundException or InvalidDataException or ArgumentException)
        {
            return "The unit register behind this draft could not be read, so it cannot be verified.";
        }

        var row = tie.Rows.SingleOrDefault(item => item.ActivityId == source.ActivityId && Same(item.FundEventId, context!.FundEventId)
            && Same(item.InvestorId, context.InvestorId));
        if (row?.Kind is not { } kind)
            return "The dealing or distribution behind this draft was corrected or withdrawn. Reject the draft and prepare it again.";
        var amount = draft.Lines.Count == 2 && draft.Lines[0].Amount == draft.Lines[1].Amount && draft.Lines[0].Side != draft.Lines[1].Side
            && draft.Lines.All(line => Same(line.Currency, tie.Scope.Currency)) ? draft.Lines[0].Amount : 0m;
        if (amount <= 0m)
            return $"A register journal has one debit and one credit of the same {tie.Scope.Currency} amount.";

        if (source.IsPayment)
        {
            // Posted, but interrupted before the draft was marked so: the retry must be able to finish.
            if (row.PaymentJournalEntryIds.Contains(draft.JournalEntryId))
                return null;
            if (!Same(context!.FundEventType, FundUnitCapitalJournals.PaymentTypeOf(kind)))
                return "The payment no longer matches the obligation it settles.";
            if (row.Status != FundUnitLedgerTieStatus.Matched)
                return "The payable must be posted correctly before it can be paid. " + row.Issue;
            return amount > row.Outstanding ? $"The payment of {amount} is more than the {row.Outstanding} still owed." : null;
        }

        if (!Same(context!.FundEventType, kind.ToString()) || draft.EntryType != kind)
            return "The draft no longer states the kind of activity the register approved.";
        if (amount != Math.Abs(row.RegisterAmount!.Value) || draft.AccountingDate != row.DealingDate || context.EffectiveDate is { } effective && effective != row.DealingDate)
            return $"The register approved {Math.Abs(row.RegisterAmount.Value)} {tie.Scope.Currency} effective {row.DealingDate:yyyy-MM-dd}; the draft states something else.";
        return row.JournalEntryIds.Any(id => id != draft.JournalEntryId)
            ? "Capital for this order is already posted. Reverse that journal before posting another." : null;
    }

    private async Task<IReadOnlyList<FundUnitRegisterState>> LoadClassesAsync(PrivateCapitalScopeDto scope, CancellationToken ct)
    {
        var records = await store.ReadAsync(Partition(scope), ct).ConfigureAwait(false);
        return Decode(records).Where(item => item.Event.Scope == scope).GroupBy(static item => item.Event.ShareClassId, StringComparer.Ordinal)
            .OrderBy(static group => group.Key, StringComparer.Ordinal).Select(static group => FundUnitRegisterState.Fold(Verify(group))).ToArray();
    }

    private async Task<IReadOnlyList<LedgerJournalEntryRecord>> ReadPostedAsync(PrivateCapitalScopeDto scope, CancellationToken ct)
    {
        if (journals is null)
            throw new NotSupportedException("The ledger tie-out needs a configured ledger journal store.");
        return (await journals.QueryAsync(new LedgerJournalEntryQuery(LedgerBookId: scope.LedgerBookId), ct).ConfigureAwait(false))
            .Where(record => !Conflicts(record.Entry.Metadata.Tags?.GetValueOrDefault("tenantId"), scope.TenantId)
                && !Conflicts(record.Entry.Metadata.Tags?.GetValueOrDefault("companyId"), scope.CompanyId)).ToArray();
    }

    private static FundUnitLedgerTieOut Compare(PrivateCapitalScopeDto scope, FundUnitRegisterState state, IReadOnlyList<FundUnitRegisterState> classes,
        IReadOnlyList<LedgerJournalEntryRecord> posted, DateOnly asOf)
    {
        posted = posted.Where(record => EffectiveDate(record) <= asOf).ToArray();
        static string EventOf(LedgerJournalEntryRecord record) => record.Entry.Metadata.FundEventId?.Trim() ?? "";
        var capital = WithoutReversed(posted, scope.Currency).ToArray();
        var dealings = capital.Where(static record => IsDealing(record.Entry.Metadata.FundEventType)).ToLookup(EventOf, StringComparer.OrdinalIgnoreCase);
        // Closed-end waterfall distributions share the book and are governed elsewhere, so only
        // distributions posted under this class are read.
        var classPrefix = FundUnitCapitalJournals.DistributionEventId(state.ShareClassId, "");
        var distributions = capital.Where(record => Same(record.Entry.Metadata.FundEventType, nameof(ManualJournalEntryTypeDto.Distribution))
            && EventOf(record).StartsWith(classPrefix, StringComparison.OrdinalIgnoreCase)).ToLookup(EventOf, StringComparer.OrdinalIgnoreCase);
        // Payments are netted rather than paired: a reversed payment and its reversal sum to nothing paid.
        var payments = posted.Where(static record => FundUnitCapitalJournals.IsPayment(record.Entry.Metadata.FundEventType)).ToLookup(EventOf, StringComparer.OrdinalIgnoreCase);

        var events = state.CapitalEvents().Where(item => item.EffectiveDate <= asOf).ToArray();
        var explained = new HashSet<Guid>();
        var rows = new List<FundUnitLedgerTieRow>();
        foreach (var item in events)
        {
            var isDistribution = item.Kind == ManualJournalEntryTypeDto.Distribution;
            // An order has one investor, so a journal naming another is a mistake to show. A
            // distribution has many, and each journal belongs to the investor it names.
            var records = isDistribution
                ? distributions[item.FundEventId].Where(record => Same(record.Entry.Metadata.InvestorId, item.InvestorId)).ToArray()
                : dealings[item.FundEventId].ToArray();
            explained.UnionWith(records.Select(static record => record.Entry.JournalEntryId));
            var paid = item.CapitalAmount > 0m ? [] : payments[item.FundEventId].Where(record => Same(record.Entry.Metadata.InvestorId, item.InvestorId)
                && Same(record.Entry.Metadata.FundEventType, FundUnitCapitalJournals.PaymentTypeOf(item.Kind))).ToArray();
            rows.Add(BuildRow(scope, item, records, paid));
        }

        // Another class in this book may own a dealing; only an event no class dealt is unexplained.
        var dealt = classes.SelectMany(static other => other.CapitalEvents()).Where(static item => item.Kind != ManualJournalEntryTypeDto.Distribution)
            .Select(static item => item.FundEventId).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var group in dealings.Where(group => !dealt.Contains(group.Key))
            .Concat(distributions.SelectMany(group => group.Where(record => !explained.Contains(record.Entry.JournalEntryId)).GroupBy(_ => group.Key)))
            .OrderBy(static group => group.Key, StringComparer.Ordinal))
        {
            var records = group.ToArray();
            rows.Add(new(group.Key, records[0].Entry.Metadata.InvestorId, EffectiveDate(records[0]), null, Equity(records, scope.Currency),
                FundUnitLedgerTieStatus.NotInRegister, records.Select(static record => record.Entry.JournalEntryId).ToArray(),
                group.Key.Length == 0 ? "A posted capital journal names no fund event."
                    : IsDealing(records[0].Entry.Metadata.FundEventType) ? "No class register in this book dealt this order."
                    : "This class register holds no such distribution entitlement."));
        }

        var registerTotal = rows.Sum(static row => row.RegisterAmount ?? 0m);
        var ledgerTotal = rows.Sum(static row => row.LedgerAmount ?? 0m);
        return new(scope, state.ShareClassId, state.Revision, registerTotal, ledgerTotal, ledgerTotal - registerTotal,
            rows.All(static row => row.Status == FundUnitLedgerTieStatus.Matched), rows);
    }

    private static FundUnitLedgerTieRow BuildRow(PrivateCapitalScopeDto scope, FundUnitCapitalEvent item,
        LedgerJournalEntryRecord[] records, LedgerJournalEntryRecord[] payments)
    {
        var equity = records.Length == 0 ? null : Equity(records, scope.Currency);
        // A redemption may also be posted straight to cash, so its own journal can hold the payment.
        decimal? paid = item.CapitalAmount > 0m ? null : CashOut(records.Concat(payments), scope.Currency);
        var paidUnknown = item.CapitalAmount < 0m && paid is null;
        var issue = records.Length == 0 ? "No posted journal carries this order as its fund event."
            : equity is null ? $"A journal line is not evidenced in {scope.Currency}."
            : equity != item.CapitalAmount ? "Posted investor equity differs from the dealt amount."
            : records.Any(record => !Same(record.Entry.Metadata.InvestorId, item.InvestorId)) ? "A journal names a different investor."
            : records.Any(record => EffectiveDate(record) != item.EffectiveDate) ? "A journal is effective on a different date."
            : paidUnknown ? $"A payment line is not evidenced in {scope.Currency}."
            : paid > -item.CapitalAmount ? "More has been paid than is owed."
            : null;
        if (records.Length == 0 && (paid ?? 0m) != 0m)
            issue = "A payment is posted but the payable it settles is not.";
        var accounts = records.Select(static record => record.Entry.Metadata.CapitalAccountId?.Trim()).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        return new(item.FundEventId, item.InvestorId, item.EffectiveDate, item.CapitalAmount, equity,
            issue is null ? FundUnitLedgerTieStatus.Matched
                : records.Length == 0 && (paid ?? 0m) == 0m ? FundUnitLedgerTieStatus.NotPosted : FundUnitLedgerTieStatus.Differs,
            records.Select(static record => record.Entry.JournalEntryId).ToArray(), issue)
        {
            Kind = item.Kind,
            ActivityId = item.ActivityId,
            CapitalAccountId = accounts is [{ Length: > 0 } account] ? account : null,
            PaymentDate = item.PaymentDate,
            Paid = paid,
            Outstanding = paid is null ? null : -item.CapitalAmount - paid,
            PaymentJournalEntryIds = payments.Select(static record => record.Entry.JournalEntryId).ToArray()
        };
    }

    private static IEnumerable<LedgerJournalEntryRecord> WithoutReversed(IReadOnlyList<LedgerJournalEntryRecord> posted, string currency)
    {
        var originals = posted.ToLookup(static record => record.Entry.JournalEntryId);
        var cancelled = new HashSet<Guid>();
        foreach (var reversal in posted)
            // A rebooking or a partial reversal also names its source but leaves capital posted, so only an exact cancellation counts.
            if (ReversedJournal(reversal) is { } source && originals[source].FirstOrDefault() is { } original && Equity([original, reversal], currency) == 0m)
                cancelled.UnionWith([source, reversal.Entry.JournalEntryId]);
        return posted.Where(record => !cancelled.Contains(record.Entry.JournalEntryId));
    }

    private static Guid? ReversedJournal(LedgerJournalEntryRecord record) =>
        Guid.TryParse(record.Entry.Metadata.Tags?.GetValueOrDefault(LedgerJournalReversal.ReversalOfTag), out var tagged) ? tagged
            : record.PostingKind == LedgerPostingKindDto.Adjustment ? record.SourceJournalEntryId : null;

    private static decimal? Equity(IEnumerable<LedgerJournalEntryRecord> records, string currency)
    {
        var lines = records.SelectMany(static record => record.Entry.Lines).Where(static line => line.Account.AccountType == LedgerAccountType.Equity).ToArray();
        return lines.Length == 0 || lines.Any(line => line.Currency is { } evidence && !Same(evidence.FunctionalCurrency, currency))
            ? null : lines.Sum(static line => line.Credit - line.Debit);
    }

    // Null means a line is in another functional currency, so no amount can be stated; nothing paid is zero.
    private static decimal? CashOut(IEnumerable<LedgerJournalEntryRecord> records, string currency)
    {
        var lines = records.SelectMany(static record => record.Entry.Lines).Where(static line => line.Account.AccountType == LedgerAccountType.Asset).ToArray();
        return lines.Any(line => line.Currency is { } evidence && !Same(evidence.FunctionalCurrency, currency)) ? null : lines.Sum(static line => line.Credit - line.Debit);
    }

    private static DateOnly EffectiveDate(LedgerJournalEntryRecord record) =>
        record.Entry.Metadata.EffectiveDate ?? DateOnly.FromDateTime(record.Entry.Timestamp.UtcDateTime);

    private static bool IsDealing(string? type) => Same(type, "Subscription") || Same(type, "Redemption");
    private static bool Conflicts(string? value, string expected) => !string.IsNullOrWhiteSpace(value) && !Same(value, expected);
    private static bool Same(string? value, string? expected) => string.Equals(value?.Trim(), expected?.Trim(), StringComparison.OrdinalIgnoreCase);
}
