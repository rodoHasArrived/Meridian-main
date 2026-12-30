using System.Globalization;
using Meridian.Contracts.Accounting.Lots;
using Meridian.Contracts.Ledger;
using Meridian.Ledger;
using Meridian.Storage.Ledger;

namespace Meridian.Ui.Shared.Services;

/// <summary>
/// Builds one book's year-to-date tax record from a single consistent ledger snapshot. Every total
/// comes from posted journals and retained lots; anything that cannot be established is named.
/// </summary>
public static class LedgerYearTaxRecordBuilder
{
    public const string Purpose = "Supports preparation by a tax professional. This is not tax advice.";

    /// <summary>What the record never covers. Shown with every record, including an empty one.</summary>
    public static readonly IReadOnlyList<string> Limits =
    [
        "Covers one ledger book and one calendar year.",
        "Wash sales are matched only against purchases in this ledger book. Purchases in any other account are not checked.",
        "Dividends are not split into qualified and ordinary, and interest is not split into taxable and exempt.",
        "Options, futures and other contracts with special tax rules get the ordinary holding-period treatment.",
        "Income reported by partnerships, trusts and funds on their own tax forms is not included unless it was posted.",
        "Not yet compared with the broker's year-end tax statement.",
    ];

    public static LedgerYearTaxRecordDto Build(LedgerBookDto book, int year, DateOnly through,
        LedgerReportingSnapshot snapshot, IReadOnlyList<LedgerAccountingPeriod> periods, DateTimeOffset evaluatedAt)
    {
        var from = new DateOnly(year, 1, 1);
        // Closing entries move results that are already counted here into equity.
        var journals = snapshot.Journals.Where(static record => record.PostingKind != LedgerPostingKindDto.ClosingEntry)
            .OrderBy(EffectiveDate).ThenBy(static record => record.GlobalSequence).ToArray();
        var gaps = new List<LedgerYearTaxGapDto>();

        var sales = BuildSales(journals, snapshot.TaxLotDisposalHistory, book, evaluatedAt);
        var gains = BuildGains(sales);
        var tieOut = BuildTieOut(journals, sales);
        var income = BuildAmounts(journals, LedgerAccountType.Revenue);
        var expenses = BuildAmounts(journals, LedgerAccountType.Expense);
        var openLots = BuildOpenLots(snapshot.OpenPositions, through, gaps);

        AddGap(gaps, "sale-amounts-missing", sales.Count(static sale => !sale.InTotals),
            "Sales left out of the gain totals because an amount is missing.");
        AddGap(gaps, "sale-not-settled", sales.Count(static sale => sale.InTotals && sale.Result.State != "Settled"),
            "Sales counted in the totals whose result can still change or lacks supporting evidence.");
        AddGap(gaps, "ledger-difference", tieOut.Differences.Count,
            "Journals where the realized result in the ledger differs from this record.");
        var saleIds = sales.Select(static sale => sale.Posting.JournalEntryId).ToHashSet();
        AddGap(gaps, "sale-corrected", journals.Where(record => record.SourceJournalEntryId is { } source && saleIds.Contains(source)
                && !saleIds.Contains(record.Entry.JournalEntryId)).Select(static record => record.SourceJournalEntryId).Distinct().Count(),
            "Sales that a later journal refers to, such as a correction. Check that the sale still stands.");
        AddGap(gaps, "unrealized-excluded", journals.Count(static record => record.Entry.Lines.Any(IsUnrealized)),
            "Journals with unrealized gains or losses, which are left out.");
        AddGap(gaps, "type-unrecognized", income.Concat(expenses).Count(static line => line.Type is OtherIncome or OtherExpense),
            "Income or expense accounts without a recognized type.");
        var used = sales.Select(static sale => sale.Posting)
            .Concat(income.Concat(expenses).SelectMany(static line => line.Postings))
            .Concat(tieOut.Differences.Select(static difference => difference.Posting))
            .DistinctBy(static posting => posting.JournalEntryId).ToArray();
        AddGap(gaps, "document-missing", used.Count(static posting => posting.Documents.Count == 0),
            "Journals behind these figures with no source document attached.");
        AddGap(gaps, "self-attested", used.Count(static posting => posting.SelfAttested),
            "Journals attested by the person who prepared them, not independently reviewed.");
        AddPeriodGaps(gaps, periods, from, through);

        return new(book.LedgerBookId, book.DisplayName, book.BaseCurrency, year, from, through, evaluatedAt, Purpose,
            gains, tieOut, sales, income, expenses, openLots, gaps, Limits);
    }

    private static LedgerYearTaxSaleDto[] BuildSales(IReadOnlyList<LedgerJournalEntryRecord> journals,
        IReadOnlyList<LedgerTaxLotDisposalHistoryRecord> disposals, LedgerBookDto book, DateTimeOffset evaluatedAt)
    {
        var byJournal = disposals.ToLookup(static disposal => disposal.JournalEntryId);
        var today = DateOnly.FromDateTime(evaluatedAt.UtcDateTime);
        return journals.SelectMany(record => byJournal[record.Entry.JournalEntryId].Select(disposal =>
        {
            var result = LedgerDisposalTaxReadService.Project(disposal, record.Entry, book.LedgerBookId, book.BaseCurrency, today);
            var known = result.Parcels.Count > 0 && result.Parcels.All(static parcel =>
                parcel.RecognizedGainOrLoss is not null && parcel.DeferredLoss is not null);
            return new LedgerYearTaxSaleDto(Posting(record, null), known, result);
        })).ToArray();
    }

    private static LedgerYearTaxGainDto[] BuildGains(IReadOnlyList<LedgerYearTaxSaleDto> sales)
    {
        var parcels = sales.Where(static sale => sale.InTotals).SelectMany(static sale => sale.Result.Parcels)
            .ToLookup(static parcel => parcel.Character);
        // Both holding periods are always present, so an absent one reads as zero sales.
        return new[] { nameof(TaxCharacter.ShortTerm), nameof(TaxCharacter.LongTerm) }.Select(character =>
        {
            string Total(Func<LedgerDisposalTaxParcelDto, string?> amount)
                => Text(parcels[character].Sum(parcel => Parse(amount(parcel))));
            return new LedgerYearTaxGainDto(character, Total(static parcel => parcel.Proceeds),
                Total(static parcel => parcel.CostBasis), Total(static parcel => parcel.EconomicGainOrLoss),
                Total(static parcel => parcel.DeferredLoss), Total(static parcel => parcel.RecognizedGainOrLoss));
        }).ToArray();
    }

    private static LedgerYearTaxTieOutDto BuildTieOut(IReadOnlyList<LedgerJournalEntryRecord> journals,
        IReadOnlyList<LedgerYearTaxSaleDto> sales)
    {
        var salesByJournal = sales.ToLookup(static sale => sale.Posting.JournalEntryId);
        decimal recordTotal = 0m, ledgerTotal = 0m;
        var differences = new List<LedgerYearTaxDifferenceDto>();
        foreach (var record in journals)
        {
            var journalSales = salesByJournal[record.Entry.JournalEntryId].ToArray();
            var ledger = record.Entry.Lines.Where(IsRealized).Sum(static line => line.Credit - line.Debit);
            var recognized = journalSales.Where(static sale => sale.InTotals)
                .SelectMany(static sale => sale.Result.Parcels).Sum(static parcel => Parse(parcel.RecognizedGainOrLoss));
            recordTotal += recognized;
            ledgerTotal += ledger;
            if (recognized != ledger)
                differences.Add(new(Posting(record, null), Text(recognized), Text(ledger), journalSales switch
                {
                    [] => "A realized result was posted without a lot sale.",
                    _ when journalSales.Any(static sale => !sale.InTotals) => "The sale is missing an amount, so it is not in the totals.",
                    _ => "The sale's lots do not add up to the posted result.",
                }));
        }
        return new(Text(recordTotal), Text(ledgerTotal), Text(recordTotal - ledgerTotal), differences);
    }

    private static LedgerYearTaxAmountDto[] BuildAmounts(IReadOnlyList<LedgerJournalEntryRecord> journals, LedgerAccountType accountType)
    {
        var sign = accountType == LedgerAccountType.Revenue ? 1m : -1m;
        return journals.SelectMany(record => record.Entry.Lines
                .Where(line => line.Account.AccountType == accountType && !IsRealized(line) && !IsUnrealized(line))
                .GroupBy(static line => line.Account.Name, StringComparer.OrdinalIgnoreCase)
                .Select(lines => (Account: lines.Key, Record: record, Amount: sign * lines.Sum(static line => line.Credit - line.Debit))))
            .GroupBy(static movement => movement.Account, StringComparer.OrdinalIgnoreCase)
            .Select(group => new LedgerYearTaxAmountDto(TypeOf(group.Key, accountType), group.Key,
                Text(group.Sum(static movement => movement.Amount)),
                group.Select(static movement => Posting(movement.Record, Text(movement.Amount))).ToArray()))
            .OrderBy(static line => line.Type, StringComparer.Ordinal).ThenBy(static line => line.AccountName, StringComparer.Ordinal)
            .ToArray();
    }

    private static LedgerYearTaxOpenLotDto[]? BuildOpenLots(LedgerReportingOpenPositions? positions, DateOnly through,
        List<LedgerYearTaxGapDto> gaps)
    {
        if (positions is null)
        {
            AddGap(gaps, "open-lots-unavailable", 1, "Open lots could not be read for this date.");
            return null;
        }
        AddGap(gaps, "open-lot-history", positions.Blockers.Count, "Lots left out because their history is incomplete.");
        AddGap(gaps, "open-lot-balance", positions.CoverageBlockers.Count,
            "Investment accounts whose open lots do not add up to the ledger balance.");
        return positions.Lots.Select(lot =>
            {
                var open = lot.ToOpenLot();
                var start = open.Acquisition.HoldingPeriodStartDate;
                return new LedgerYearTaxOpenLotDto(lot.LotId, lot.Account.Name, lot.Account.Symbol, lot.AcquiredDate, start,
                    Text(open.OpenQuantity), Text(open.OpenFunctionalCostBasis),
                    open.Acquisition.Direction == OpenLotDirection.Long ? TaxCharacterRule.Classify(start, through).ToString() : null);
            })
            .OrderBy(static lot => lot.Symbol ?? lot.AccountName, StringComparer.OrdinalIgnoreCase)
            .ThenBy(static lot => lot.AcquiredDate).ThenBy(static lot => lot.LotId, StringComparer.Ordinal).ToArray();
    }

    private static void AddPeriodGaps(List<LedgerYearTaxGapDto> gaps, IReadOnlyList<LedgerAccountingPeriod> periods,
        DateOnly from, DateOnly through)
    {
        var inYear = periods.Where(period => period.StartDate <= through && period.EndDate >= from)
            .OrderBy(static period => period.StartDate).ToArray();
        AddGap(gaps, "period-open", inYear.Count(static period => !string.Equals(period.Status, "HardClosed", StringComparison.Ordinal)),
            "Accounting periods in this range that are not closed. Figures in them can still change.");
        var next = from;
        var uncovered = 0;
        foreach (var period in inYear)
        {
            if (period.StartDate > next)
                uncovered += period.StartDate.DayNumber - next.DayNumber;
            if (period.EndDate >= next)
                next = period.EndDate.AddDays(1);
        }
        if (next <= through)
            uncovered += through.DayNumber - next.DayNumber + 1;
        AddGap(gaps, "period-missing", uncovered, "Days in this range with no accounting period, so nothing could be posted to them.");
    }

    private const string OtherIncome = "Other income";
    private const string OtherExpense = "Other expense";

    private static string TypeOf(string account, LedgerAccountType accountType) => account.Trim().ToUpperInvariant() switch
    {
        "DIVIDEND INCOME" => "Dividends",
        "CASH INTEREST INCOME" or "COUPON INCOME" => "Interest",
        "SHORT REBATE INCOME" => "Short sale rebates",
        "CORPORATE ACTION INCOME" or "CORPORATE ACTION DISTRIBUTION" => "Corporate action distributions",
        "REALIZED FX GAIN" => "Currency gains",
        "REALIZED FX LOSS" => "Currency losses",
        "COMMISSION EXPENSE" => "Commissions",
        "MARGIN INTEREST EXPENSE" => "Margin interest",
        "WITHHOLDING TAX EXPENSE" => "Tax withheld",
        "DIVIDEND EXPENSE" or "COUPON EXPENSE" => "Payments in lieu on short positions",
        "STOCK BORROW FEE EXPENSE" => "Stock borrow fees",
        "MANAGEMENT FEE EXPENSE" or "PERFORMANCE FEE EXPENSE" or "FUND OPERATING EXPENSE" => "Fees and operating expenses",
        _ => accountType == LedgerAccountType.Revenue ? OtherIncome : OtherExpense,
    };

    private static bool IsRealized(LedgerEntry line)
        => line.Account.Name == LedgerAccounts.RealizedGain.Name || line.Account.Name == LedgerAccounts.RealizedLoss.Name;

    private static bool IsUnrealized(LedgerEntry line)
        => line.Account.AccountType is LedgerAccountType.Revenue or LedgerAccountType.Expense &&
           line.Account.Name.StartsWith("Unrealized ", StringComparison.OrdinalIgnoreCase);

    private static LedgerYearTaxPostingDto Posting(LedgerJournalEntryRecord record, string? amount)
        => new(record.Entry.JournalEntryId, record.PeriodId, EffectiveDate(record), record.Entry.Description, amount,
            record.Entry.Metadata.PreparerAttestation is not null || LedgerAccountOpeningMetadata.IsSelfAttested(record.Entry.Metadata)
                || LedgerStatementTradeMetadata.IsSelfAttested(record.Entry.Metadata),
            record.Entry.Metadata.EvidenceReferences.Select(static evidence => new LedgerYearTaxDocumentDto(
                evidence.EvidenceId, evidence.Kind, evidence.Description ?? evidence.SourceReference ?? evidence.EvidenceId)).ToArray());

    private static DateOnly EffectiveDate(LedgerJournalEntryRecord record)
        => record.Entry.Metadata.EffectiveDate ?? DateOnly.FromDateTime(record.Entry.Timestamp.UtcDateTime);

    private static void AddGap(List<LedgerYearTaxGapDto> gaps, string code, int count, string message)
    {
        if (count > 0)
            gaps.Add(new(code, message, count));
    }

    private static decimal Parse(string? value) => decimal.Parse(value!, NumberStyles.Number, CultureInfo.InvariantCulture);

    private static string Text(decimal value) => value.ToString("0.############################", CultureInfo.InvariantCulture);
}
