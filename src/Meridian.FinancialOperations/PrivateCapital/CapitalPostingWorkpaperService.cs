using Meridian.Contracts.FundStructure;
using Meridian.Contracts.Ledger;
using Meridian.Core.ReferenceData;
using Meridian.Ledger;
using Meridian.Storage.Ledger;

namespace Meridian.FinancialOperations.PrivateCapital;

/// <summary>Reconciles simple manual investor subscriptions and redemptions to currency-evidenced equity postings.</summary>
public sealed class CapitalPostingWorkpaperService(IManualJournalEntryDraftStore draftStore, ILedgerJournalStore journals)
{
    public async Task<CapitalPostingWorkpaperDto?> GetAsync(PrivateCapitalScopeDto scope, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        scope = PrivateCapitalAuthorityRules.NormalizeScope(scope);
        var book = await journals.GetLedgerBookAsync(scope.LedgerBookId, ct).ConfigureAwait(false);
        if (book is null || book.LedgerBookId != scope.LedgerBookId || !Same(book.FundProfileId, scope.FundProfileId)
            || book.FundStructureNodeKind != FundStructureNodeKindDto.Entity
            || !Same(book.FundStructureNodeId.ToString("D"), scope.EntityId) || !Same(book.BaseCurrency, scope.Currency))
            return null;

        // Observe drafts first. A durable journal wins even if the draft read still says Approved.
        var retained = await draftStore.ListAsync(scope.FundProfileId, scope.LedgerBookId, ct, scope.TenantId, scope.CompanyId)
            .ConfigureAwait(false);
        var drafts = retained.Where(draft => draft.LedgerBookId == scope.LedgerBookId
            && Same(draft.FundProfileId, scope.FundProfileId) && Same(draft.TenantId, scope.TenantId)
            && Same(draft.CompanyId, scope.CompanyId) && (draft.EntityId is null || Same(draft.EntityId, scope.EntityId))
            && draft.EntryType is ManualJournalEntryTypeDto.Subscription or ManualJournalEntryTypeDto.Redemption)
            .ToLookup(draft => draft.JournalEntryId);
        var posted = await journals.QueryAsync(new LedgerJournalEntryQuery(LedgerBookId: scope.LedgerBookId), ct)
            .ConfigureAwait(false);
        var records = posted.Where(record =>
        {
            var metadata = record.Entry.Metadata;
            return Same(metadata.Tags?.GetValueOrDefault("tenantId"), scope.TenantId)
                && Same(metadata.Tags?.GetValueOrDefault("companyId"), scope.CompanyId)
                && !Conflicts(metadata.ProjectId, scope.FundProfileId)
                && !Conflicts(metadata.LedgerBook, scope.LedgerBookId.ToString("D"))
                && !record.Entry.Lines.Any(line => Conflicts(line.Dimensions?.EntityId, scope.EntityId)
                    || Conflicts(line.Dimensions?.FundId, scope.FundProfileId)
                    || Conflicts(line.Dimensions?.BookId, scope.LedgerBookId.ToString("D")))
                && (drafts.Contains(record.Entry.JournalEntryId)
                    || IsDealing(metadata.FundEventType) || IsDealing(metadata.Tags?.GetValueOrDefault("manualJournalEntryType")));
        }).ToLookup(record => record.Entry.JournalEntryId);

        var unverifiedDrafts = new HashSet<Guid>();
        foreach (var record in posted)
        {
            var id = record.Entry.JournalEntryId;
            if (drafts.Contains(id) && !records.Contains(id))
                unverifiedDrafts.Add(id);
        }
        foreach (var record in records.SelectMany(group => group))
        {
            if (Guid.TryParse(record.Entry.Metadata.Tags?.GetValueOrDefault("manualJournalEntryId"), out var claimed)
                && claimed != record.Entry.JournalEntryId && drafts.Contains(claimed))
                unverifiedDrafts.Add(claimed);
        }

        var rows = new List<CapitalPostingWorkpaperRowDto>();
        foreach (var id in drafts.Select(group => group.Key).Union(records.Select(group => group.Key)).Order())
        {
            ct.ThrowIfCancellationRequested();
            var sources = drafts[id].ToArray();
            var matches = records[id].ToArray();
            if (sources.Length > 1 || matches.Length > 1)
            {
                rows.Add(new(id, null, null, null, null, null, "Exception", null, null, null,
                    "Multiple source drafts or ledger journals claim this identity."));
                continue;
            }
            var draft = sources.SingleOrDefault();
            var record = matches.SingleOrDefault();
            if (draft is null)
            {
                rows.Add(UnmatchedPosting(scope, record!));
                continue;
            }
            if (record is null && draft.Status is ManualJournalEntryStatusDto.Draft or ManualJournalEntryStatusDto.NeedsFix or ManualJournalEntryStatusDto.Rejected)
                continue;

            var row = BuildRow(scope, draft, record);
            if (unverifiedDrafts.Contains(id))
                row = row with { Status = "Exception", Issue = "A conflicting posting identity prevents a unique scoped match." };
            if (record is not null && row.Status == "Exception")
            {
                // A damaged draft cannot remove independently evidenced equity from the ledger column.
                var ledger = UnmatchedPosting(scope, record);
                if (ledger.LedgerAmount.HasValue)
                    row = row with
                    {
                        Currency = ledger.Currency,
                        LedgerAmount = ledger.LedgerAmount,
                        ActivityAmount = Same(ledger.Currency, row.Currency) ? row.ActivityAmount : null
                    };
            }
            rows.Add(row);
        }

        var totals = rows.Where(row => row.Status is "Pending" or "Posted" || row.LedgerAmount.HasValue)
            .GroupBy(row => row.Currency!, StringComparer.Ordinal)
            .OrderBy(group => group.Key, StringComparer.Ordinal)
            .Select(group => new CapitalPostingCurrencyTotalDto(group.Key,
                group.Where(row => row.Status == "Pending").Sum(row => row.ActivityAmount!.Value),
                group.Where(row => row.Status == "Posted").Sum(row => row.ActivityAmount!.Value),
                group.Sum(row => row.LedgerAmount ?? 0m)))
            .ToArray();
        return new(scope.FundProfileId, scope.LedgerBookId, rows, totals);
    }

    private static CapitalPostingWorkpaperRowDto UnmatchedPosting(PrivateCapitalScopeDto scope, LedgerJournalEntryRecord record)
    {
        var metadata = record.Entry.Metadata;
        var row = new CapitalPostingWorkpaperRowDto(null, record.Entry.JournalEntryId, record.PeriodId.ToString("D"),
            metadata.FundEventId, metadata.CapitalAccountId, metadata.InvestorId, "Exception", null, null, null,
            "Posted dealing journal has no matching scoped manual draft.");
        if (!Same(metadata.ProjectId, scope.FundProfileId) || !Same(metadata.LedgerBook, scope.LedgerBookId.ToString("D"))
            || string.IsNullOrWhiteSpace(metadata.FundEventId) || string.IsNullOrWhiteSpace(metadata.CapitalAccountId)
            || string.IsNullOrWhiteSpace(metadata.InvestorId))
            return row with
            {
                JournalEntryId = null,
                PeriodId = null,
                FundEventId = null,
                CapitalAccountId = null,
                InvestorId = null,
                Issue = "Unmatched posted journal lacks complete dealing scope."
            };
        var amount = ObservedEquity(scope, record, metadata.CapitalAccountId, metadata.InvestorId);
        return amount is null ? row : row with { Currency = amount.Currency, LedgerAmount = amount.Amount };
    }

    private static CapitalPostingWorkpaperRowDto BuildRow(PrivateCapitalScopeDto scope, ManualJournalEntryDraftDto draft,
        LedgerJournalEntryRecord? record)
    {
        var context = draft.TreasuryContext;
        var row = new CapitalPostingWorkpaperRowDto(draft.JournalEntryId, record?.Entry.JournalEntryId,
            record?.PeriodId.ToString("D") ?? draft.PeriodId, context?.FundEventId, context?.CapitalAccountId,
            context?.InvestorId, "Exception", null, null, null, null);
        if (!Same(draft.EntityId, scope.EntityId) || context is null || string.IsNullOrWhiteSpace(context.FundEventId)
            || string.IsNullOrWhiteSpace(context.InvestorId) || string.IsNullOrWhiteSpace(context.CapitalAccountId)
            || !Same(context.FundEventType, draft.EntryType.ToString()))
            return row with { Issue = "The draft lacks consistent entity, dealing event or investor capital-account evidence." };
        if (draft.ReversalOfJournalEntryId.HasValue || draft.RebookedFromJournalEntryId.HasValue
            || draft.Status is ManualJournalEntryStatusDto.Reversed or ManualJournalEntryStatusDto.Rebooked)
            return row with { Issue = "Correction and reversal chains require separate review." };
        if (!Same(draft.Currency, scope.Currency) || draft.Lines.Any(line => !Same(line.Currency, scope.Currency)))
            return row with { Issue = "The draft and every line must evidence the functional book currency." };
        if (draft.Lines.Count != 2 || draft.Lines.Any(line => line.Amount <= 0m)
            || draft.Lines.Count(line => line.Side == AccountingTemplateLineSideDto.Debit) != 1
            || draft.Lines.Count(line => line.Side == AccountingTemplateLineSideDto.Credit) != 1
            || draft.Lines[0].Amount != draft.Lines[1].Amount)
            return row with { Issue = "Only balanced two-leg dealing journals with one positive amount are supported." };
        if (draft.Lines.Any(line => Conflicts(line.EntityId, scope.EntityId)
            || Conflicts(line.Dimensions?.EntityId, scope.EntityId) || Conflicts(line.Dimensions?.FundId, scope.FundProfileId)
            || Conflicts(line.Dimensions?.BookId, scope.LedgerBookId.ToString("D"))
            || Conflicts(line.Dimensions?.InvestorId, context.InvestorId) || Conflicts(line.Dimensions?.CapitalAccountId, context.CapitalAccountId)))
            return row with { Issue = "Draft line dimensions conflict with the scoped capital activity." };

        var planned = PlannedAmount(scope, draft);
        if (planned is null)
            return row with { Issue = "Both draft legs must agree on original amount, denomination, functional amount and exchange rate." };
        row = row with { Currency = planned.Currency, ActivityAmount = planned.Amount };
        if (record is null)
            return draft.Status is ManualJournalEntryStatusDto.Submitted or ManualJournalEntryStatusDto.Approved
                ? row with { Status = "Pending" }
                : row with { Issue = "Draft lifecycle state has no matching scoped ledger posting." };

        var metadata = record.Entry.Metadata;
        if (record.Entry.JournalEntryId != draft.JournalEntryId
            || !Guid.TryParse(metadata.Tags?.GetValueOrDefault("manualJournalEntryId"), out var draftId) || draftId != draft.JournalEntryId
            || !Same(metadata.ProjectId, scope.FundProfileId) || !Same(metadata.LedgerBook, scope.LedgerBookId.ToString("D"))
            || !Same(metadata.FundEventId, context.FundEventId) || !Same(metadata.FundEventType, context.FundEventType)
            || !Same(metadata.InvestorId, context.InvestorId) || !Same(metadata.CapitalAccountId, context.CapitalAccountId))
            return row with { Issue = "Ledger and draft source identities or capital-account scope disagree." };

        var observed = ObservedEquity(scope, record, context.CapitalAccountId, context.InvestorId);
        if (observed is null)
            return row with { Issue = "Expected a two-leg journal with one currency-evidenced equity leg in the investor scope." };
        if (!Same(observed.Currency, planned.Currency))
            return row with { Issue = "Posted and planned original denominations disagree." };
        string? issue = null;
        if (observed != planned)
            issue = "Signed original amount, functional equity movement or exchange rate differs from the retained draft.";
        else if (draft.Status is ManualJournalEntryStatusDto.Draft or ManualJournalEntryStatusDto.Rejected or ManualJournalEntryStatusDto.NeedsFix
            || record.AccountingBasis != draft.AccountingBasis
            || Guid.TryParse(draft.PeriodId, out var periodId) && periodId != record.PeriodId)
            issue = "Scoped ledger posting disagrees with draft lifecycle, accounting basis or period.";
        return row with { Status = "Posted", LedgerAmount = observed.Amount, Issue = issue };
    }

    private sealed record DealingAmount(string Currency, decimal Amount, decimal FunctionalAmount, decimal Rate);

    private static DealingAmount? PlannedAmount(PrivateCapitalScopeDto scope, ManualJournalEntryDraftDto draft)
    {
        var first = draft.Lines[0];
        var original = first.TransactionCurrency;
        var other = draft.Lines[1].TransactionCurrency;
        var sign = draft.EntryType == ManualJournalEntryTypeDto.Subscription ? 1m : -1m;
        if (original is null && other is null)
            return new(scope.Currency, sign * first.Amount, sign * first.Amount, 1m);
        if (original is null || other is null || !Same(original.Currency, other.Currency)
            || original.Amount != other.Amount || original.FxRateToFunctional != other.FxRateToFunctional
            || !ValidConversion(original.Currency, original.Amount, original.FxRateToFunctional, first.Amount, scope.Currency))
            return null;
        return new(original.Currency.Trim().ToUpperInvariant(), sign * original.Amount, sign * first.Amount, original.FxRateToFunctional);
    }

    // The narrow dealing workpaper accepts exact conversions only. Rounded or asymmetric FX requires review.
    private static bool ValidConversion(string denomination, decimal original, decimal rate, decimal functional, string bookCurrency)
    {
        if (string.IsNullOrWhiteSpace(denomination) || !CurrencyCodeCatalog.IsRecognized(denomination.Trim().ToUpperInvariant())
            || original <= 0m || rate <= 0m || Same(denomination, bookCurrency) && rate != 1m)
            return false;
        try
        {
            return original * rate == functional;
        }
        catch (OverflowException)
        {
            return false;
        }
    }

    private static DealingAmount? ObservedEquity(PrivateCapitalScopeDto scope, LedgerJournalEntryRecord record,
        string capitalAccountId, string investorId)
    {
        var equity = record.Entry.Lines.Where(line => line.Account.AccountType == LedgerAccountType.Equity).ToArray();
        if (equity.Length != 1 || record.Entry.Lines.Count != 2)
            return null;
        var leg = equity[0];
        if (!Same(leg.Currency?.FunctionalCurrency, scope.Currency)
            || Conflicts(leg.Dimensions?.FundId, scope.FundProfileId) || Conflicts(leg.Dimensions?.EntityId, scope.EntityId)
            || Conflicts(leg.Dimensions?.BookId, scope.LedgerBookId.ToString("D"))
            || Conflicts(leg.Dimensions?.CapitalAccountId, capitalAccountId) || Conflicts(leg.Dimensions?.InvestorId, investorId))
            return null;
        var currency = leg.Currency!;
        var other = record.Entry.Lines.Single(line => line.Account.AccountType != LedgerAccountType.Equity);
        var counterpart = other.Currency;
        var transactionAmount = currency.TransactionDebit + currency.TransactionCredit;
        var functionalAmount = leg.Credit + leg.Debit;
        if (counterpart is null || !Same(currency.TransactionCurrency, counterpart.TransactionCurrency)
            || !Same(counterpart.FunctionalCurrency, scope.Currency) || counterpart.FxRateToFunctional != currency.FxRateToFunctional
            || counterpart.TransactionDebit != currency.TransactionCredit || counterpart.TransactionCredit != currency.TransactionDebit
            || leg.Credit != other.Debit || leg.Debit != other.Credit
            || !ValidConversion(currency.TransactionCurrency, transactionAmount, currency.FxRateToFunctional, functionalAmount, scope.Currency))
            return null;
        return new(currency.TransactionCurrency, currency.TransactionCredit - currency.TransactionDebit,
            leg.Credit - leg.Debit, currency.FxRateToFunctional);
    }

    private static bool IsDealing(string? type) => Same(type, "Subscription") || Same(type, "Redemption");
    private static bool Conflicts(string? value, string expected) => !string.IsNullOrWhiteSpace(value) && !Same(value, expected);
    private static bool Same(string? value, string? expected) =>
        !string.IsNullOrWhiteSpace(value) && string.Equals(value.Trim(), expected?.Trim(), StringComparison.OrdinalIgnoreCase);
}
