using System.Globalization;
using Meridian.Contracts.FundStructure;
using Meridian.Contracts.Workstation;
using Meridian.Execution.Sdk;

namespace Meridian.Ui.Shared.Services;

// Why an account's value changed between two recorded balances. It rests on the same inputs and the
// same withholding rules as the performance read, so a bridge is never shown
// where performance is withheld. It is also withheld when cash is known to have posted after a balance.
public sealed partial class BrokeragePortfolioSyncService
{
    public async Task<BrokerageValueBridgeDto> GetValueBridgeAsync(
        Guid fundAccountId,
        DateOnly? from,
        DateOnly? to,
        CancellationToken ct = default)
    {
        var (performance, entries, timeline, holdingsTransferred, _) = await ReadPerformanceAsync(fundAccountId, from, to, ct).ConfigureAwait(false);
        var reasons = new List<string>();
        if (holdingsTransferred is not null)
            reasons.Add(holdingsTransferred);
        IReadOnlyList<DateOnly> nearestOpening = [];
        IReadOnlyList<DateOnly> nearestClosing = [];

        var openingDate = from ?? (timeline.Count > 0 ? timeline.Min(static row => row.AsOfDate) : null);
        var closingDate = to ?? (timeline.Count > 0 ? timeline.Max(static row => row.AsOfDate) : null);
        var missingOpening = openingDate is { } opening && timeline.All(row => row.AsOfDate != opening);
        var missingClosing = closingDate is { } closing && timeline.All(row => row.AsOfDate != closing);
        if (missingOpening || missingClosing)
        {
            var recorded = (await GetBalanceHistoryAsync(fundAccountId, null, null, ct).ConfigureAwait(false))
                .Select(static row => row.AsOfDate).Distinct().Order().ToArray();
            // A suggestion replaces one date and leaves the other, so it must fall strictly before the
            // closing date or after the opening date, whether that date is given or still to be chosen.
            DateOnly? latest = missingClosing ? Neighbours(recorded, closingDate!.Value).Cast<DateOnly?>().LastOrDefault()
                : closingDate ?? recorded.Cast<DateOnly?>().LastOrDefault();
            if (closingDate < latest)
                latest = closingDate;
            var earliest = openingDate ?? recorded.Cast<DateOnly?>().FirstOrDefault();
            if (missingOpening)
                nearestOpening = NearestDates(recorded, openingDate!.Value, date => date < latest, "earlier than the closing date", reasons);
            if (missingClosing)
                nearestClosing = NearestDates(recorded, closingDate!.Value, date => date > earliest, "later than the opening date", reasons);
        }

        foreach (var row in timeline.Where(row => (row.AsOfDate == openingDate || row.AsOfDate == closingDate)
            && row.SecuritiesMarketValue is null))
            reasons.Add($"The balance for {IsoDate(row.AsOfDate)} gives cash only. The value of the holdings is not known.");

        // A synced balance is taken when the sync runs, not at the end of the day. Cash known to have
        // posted later that day is not in it, and the remainder would absorb the opposite amount.
        foreach (var row in timeline.Where(row => row.AsOfDate == openingDate || row.AsOfDate == closingDate))
        {
            var later = BalanceTakenAt(row) is not { } takenAt ? 0 : entries.Count(entry => entry.PostedAt > takenAt
                && DateOnly.FromDateTime(entry.PostedAt.UtcDateTime) == row.AsOfDate
                && BridgeLine(entry) != BrokerageValueBridgeLineKind.Remainder);
            if (later > 0)
                reasons.Add($"{later} cash row(s) posted after the {IsoDate(row.AsOfDate)} balance was taken at {UtcTime(row.RecordedAt)} UTC. That balance may not include them. Choose another date.");
        }

        if (reasons.Count > 0 || !performance.HasSufficientHistory || performance is not
            { BeginningEquity: { } openingValue, EndingEquity: { } closingValue, Currency: { } currency })
        {
            reasons.AddRange(performance.Warnings);
            return Bridge(performance, null, null, null, [], reasons, []) with
            {
                IsAvailable = false,
                NearestOpeningDates = nearestOpening,
                NearestClosingDates = nearestClosing
            };
        }

        // Balances are treated as end of day, so cash dated on the opening date is not counted again. The
        // return kernel uses the same rule. It is an assumption, and a note below says so.
        var rows = entries.Where(entry => DateOnly.FromDateTime(entry.PostedAt.UtcDateTime) > openingDate)
            .ToLookup(BridgeLine);
        BrokerageValueBridgeLineDto Line(BrokerageValueBridgeLineKind kind, string label) =>
            new(kind, label, rows[kind].Sum(static entry => entry.Amount), rows[kind].Select(ToBridgeEntry).ToArray());

        var fills = (await GetFillHistoryAsync(fundAccountId, ct).ConfigureAwait(false))
            .Where(fill => DateOnly.FromDateTime(fill.FilledAt.UtcDateTime) is var date && date > openingDate && date <= closingDate)
            .ToArray();

        var lines = new List<BrokerageValueBridgeLineDto>
        {
            Line(BrokerageValueBridgeLineKind.DepositsLessWithdrawals, "Deposits less withdrawals"),
            Line(BrokerageValueBridgeLineKind.DividendsAndInterest, "Dividends and interest received"),
            Line(BrokerageValueBridgeLineKind.FeesAndInterestCharged, "Fees and interest charged"),
        };
        void AddIfRecorded(BrokerageValueBridgeLineKind kind, string label)
        {
            if (rows[kind].Any())
                lines.Add(Line(kind, label));
        }
        AddIfRecorded(BrokerageValueBridgeLineKind.CapitalGainDistributions, "Capital gain distributions");
        AddIfRecorded(BrokerageValueBridgeLineKind.ReturnOfCapital, "Return of capital");
        AddIfRecorded(BrokerageValueBridgeLineKind.WithholdingTax, "Withholding tax");
        lines.Add(Line(BrokerageValueBridgeLineKind.OtherCash, "Other or unclassified cash"));
        // Purchases and sales swap cash for holdings at the traded price, so they leave the value
        // unchanged. So does a holding given up for cash in a merger. That cash is therefore not a line: it would be reversed inside the remainder.
        lines.Add(new(BrokerageValueBridgeLineKind.Remainder, "Price movement and unrecorded activity",
            closingValue - openingValue - lines.Sum(static line => line.Amount),
            TradeEntries(rows[BrokerageValueBridgeLineKind.Remainder], fills)));

        var notes = new List<string>
        {
            "The last line is what the recorded cash does not explain. It includes price changes, trades that had not settled on either date, and anything the broker did not report as cash.",
            "Buying, selling or a merger for cash swaps cash for holdings, so it is not a line of its own.",
            "Each balance is treated as the value at the end of its UTC day."
        };
        int RowsOn(DateOnly? date) => entries.Count(entry => DateOnly.FromDateTime(entry.PostedAt.UtcDateTime) == date
            && BridgeLine(entry) != BrokerageValueBridgeLineKind.Remainder);
        string Taken(DateOnly? date) => BalanceTakenAt(timeline.First(row => row.AsOfDate == date)) is { } takenAt ? $" at {UtcTime(takenAt)} UTC" : "";
        // A row can carry a date and no time, so neither end can be settled by comparing clocks.
        if (RowsOn(openingDate) is > 0 and var openingDayRows)
            notes.Add($"{openingDayRows} cash row(s) dated on the opening date are not counted. The opening balance was taken{Taken(openingDate)} and may not include them. If it does not, the last line holds their amount.");
        if (RowsOn(closingDate) is > 0 and var closingDayRows)
            notes.Add($"{closingDayRows} cash row(s) dated on the closing date are counted. The closing balance was taken{Taken(closingDate)} and may not include them. If it does not, the last line holds the opposite amount.");
        var commissioned = fills.Count(static fill => fill.Commission is not (null or 0m));
        if (commissioned > 0)
            notes.Add($"{commissioned} trade(s) carried a commission. No currency is recorded for it, so it is not added to fees. It is in the last line unless the broker also charged it as a fee.");
        var unclassified = rows[BrokerageValueBridgeLineKind.OtherCash].Count();
        if (unclassified > 0)
            notes.Add($"{unclassified} cash row(s) are unclassified: Meridian does not recognize the broker's type, or the broker's records disagree. If any of it paid for a trade, the opposite amount is in the last line.");
        notes.AddRange(performance.Warnings);
        return Bridge(performance, currency, openingValue, closingValue, lines, [], notes);
    }

    private static BrokerageValueBridgeDto Bridge(BrokeragePortfolioPerformanceDto performance, string? currency,
        decimal? openingValue, decimal? closingValue, IReadOnlyList<BrokerageValueBridgeLineDto> lines,
        IReadOnlyList<string> reasons, IReadOnlyList<string> notes)
        => new(performance.FundAccountId, performance.ProviderId, performance.ExternalAccountId, performance.From, performance.To,
            IsAvailable: true,
            OpeningDate: performance.Points.Count > 0 ? performance.Points[0].Date : null,
            ClosingDate: performance.Points.Count > 0 ? performance.Points[^1].Date : null,
            currency, openingValue, closingValue, lines, reasons.Distinct(StringComparer.Ordinal).ToArray(), notes,
            NearestOpeningDates: [], NearestClosingDates: [], performance.SyncedAt)
        { LinkId = performance.LinkId, Coverage = performance.Coverage };

    // Interest carries one category whichever way it runs. Interest paid by the account is margin
    // interest, a cost; it must not be netted out of sight against interest received.
    private static BrokerageValueBridgeLineKind BridgeLine(BrokerageCashFlowEntryDto entry) => entry.Category switch
    {
        _ when PerformanceReturnFigures.IsExternalCapital(entry) => BrokerageValueBridgeLineKind.DepositsLessWithdrawals,
        "Interest" when entry.Amount < 0m => BrokerageValueBridgeLineKind.FeesAndInterestCharged,
        "Dividend" or "Interest" => BrokerageValueBridgeLineKind.DividendsAndInterest,
        "Fee" => BrokerageValueBridgeLineKind.FeesAndInterestCharged,
        CapitalGainCategory => BrokerageValueBridgeLineKind.CapitalGainDistributions,
        ReturnOfCapitalCategory => BrokerageValueBridgeLineKind.ReturnOfCapital,
        WithholdingTaxCategory => BrokerageValueBridgeLineKind.WithholdingTax,
        "Trade" or "Option Premium" or MergerCashCategory => BrokerageValueBridgeLineKind.Remainder,
        _ => BrokerageValueBridgeLineKind.OtherCash
    };

    private static BrokerageValueBridgeEntryDto ToBridgeEntry(BrokerageCashFlowEntryDto entry)
        => new(entry.TransactionId, entry.TransactionType, entry.Category, entry.Amount, entry.PostedAt, entry.Symbol, entry.Description);

    // A fill gives quantity and price but no cash amount or currency, so it is listed without an amount.
    // One the broker also sent as a cash row is listed once, as the cash row.
    private static BrokerageValueBridgeEntryDto[] TradeEntries(IEnumerable<BrokerageCashFlowEntryDto> cashRows,
        IReadOnlyList<FundAccountBrokerageFillDto> fills)
    {
        var cash = cashRows.ToArray();
        var unmatched = cash.ToList();
        var listed = new List<BrokerageValueBridgeEntryDto>(cash.Select(ToBridgeEntry));
        foreach (var fill in fills)
        {
            var index = unmatched.FindIndex(row => row.TransactionId == fill.FillId || IsSameTrade(row, fill));
            if (index >= 0)
                unmatched.RemoveAt(index);
            else
                listed.Add(new(fill.FillId, "FILL", "Trade", Amount: null, fill.FilledAt, fill.Symbol, DescribeFill(fill)));
        }
        return listed.OrderByDescending(static entry => entry.PostedAt).ThenBy(static entry => entry.TransactionId, StringComparer.Ordinal).ToArray();
    }

    private static bool IsSameTrade(BrokerageCashFlowEntryDto row, FundAccountBrokerageFillDto fill)
    {
        var gross = fill.Quantity * fill.Price * (fill.Side == nameof(OrderSide.Sell) ? 1m : -1m);
        return gross != 0m && string.Equals(row.Symbol, fill.Symbol, StringComparison.OrdinalIgnoreCase)
            && row.PostedAt.UtcDateTime.Date == fill.FilledAt.UtcDateTime.Date
            && (row.Amount == gross || row.Amount == gross - (fill.Commission ?? 0m));
    }

    private static string DescribeFill(FundAccountBrokerageFillDto fill)
        => string.Create(CultureInfo.InvariantCulture, $"{fill.Side} {fill.Quantity:0.############}")
            + (fill.Price > 0m ? string.Create(CultureInfo.InvariantCulture, $" at {fill.Price:0.############}") : ", price not given")
            + (fill.Commission is { } commission and not 0m ? string.Create(CultureInfo.InvariantCulture, $", commission {commission:0.############}") : "");

    // Known only for a balance a sync recorded on its own day. A balance entered by hand, or later, says nothing about the time.
    private static DateTimeOffset? BalanceTakenAt(AccountBalanceSnapshotDto row)
        => row.Source?.StartsWith(BrokerageBalanceSourcePrefix, StringComparison.OrdinalIgnoreCase) == true
            && DateOnly.FromDateTime(row.RecordedAt.UtcDateTime) == row.AsOfDate ? row.RecordedAt : null;

    private static string UtcTime(DateTimeOffset at) => at.UtcDateTime.ToString("HH:mm", CultureInfo.InvariantCulture);

    private static DateOnly[] Neighbours(IEnumerable<DateOnly> recorded, DateOnly requested)
        => recorded.Where(date => date < requested).TakeLast(1)
            .Concat(recorded.Where(date => date > requested).Take(1)).ToArray();

    private static DateOnly[] NearestDates(DateOnly[] recorded, DateOnly requested, Func<DateOnly, bool> usable,
        string usableMeans, List<string> reasons)
    {
        var nearest = Neighbours(recorded.Where(usable), requested);
        reasons.Add($"No balance is recorded for {IsoDate(requested)}. " + (recorded.Length == 0
            ? "No other balance is recorded for this account."
            : nearest.Length == 0 ? $"No recorded balance is {usableMeans}."
            : $"The nearest recorded {(nearest.Length == 1 ? "date is" : "dates are")} {string.Join(" and ", nearest.Select(IsoDate))}."));
        return nearest;
    }

    private static string IsoDate(DateOnly date) => date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
}
