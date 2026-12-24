using System.Globalization;
using Meridian.Contracts.FundStructure;
using Meridian.Contracts.Workstation;

namespace Meridian.Ui.Shared.Services;

// Why an account's value changed between two recorded balances. It rests on the same inputs and the
// same withholding rules as the performance read, so the two can never disagree about availability.
public sealed partial class BrokeragePortfolioSyncService
{
    public async Task<BrokerageValueBridgeDto> GetValueBridgeAsync(
        Guid fundAccountId,
        DateOnly? from,
        DateOnly? to,
        CancellationToken ct = default)
    {
        var (performance, entries, timeline) = await ReadPerformanceAsync(fundAccountId, from, to, ct).ConfigureAwait(false);
        var reasons = new List<string>();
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
            if (missingOpening)
                nearestOpening = NearestDates(recorded, openingDate!.Value, reasons);
            if (missingClosing)
                nearestClosing = NearestDates(recorded, closingDate!.Value, reasons);
        }

        foreach (var row in timeline.Where(row => (row.AsOfDate == openingDate || row.AsOfDate == closingDate)
            && row.SecuritiesMarketValue is null))
            reasons.Add($"The balance for {IsoDate(row.AsOfDate)} gives cash only. The value of the holdings is not known.");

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

        // Balances are end of day, so cash dated on the opening date is already in the opening value.
        // The return kernel uses the same rule.
        var rows = entries.Where(entry => DateOnly.FromDateTime(entry.PostedAt.UtcDateTime) > openingDate)
            .ToLookup(BridgeLine);
        BrokerageValueBridgeLineDto Line(BrokerageValueBridgeLineKind kind, string label) =>
            new(kind, label, rows[kind].Sum(static entry => entry.Amount), rows[kind].Select(ToBridgeEntry).ToArray());

        var lines = new List<BrokerageValueBridgeLineDto>
        {
            Line(BrokerageValueBridgeLineKind.DepositsLessWithdrawals, "Deposits less withdrawals"),
            Line(BrokerageValueBridgeLineKind.DividendsAndInterest, "Dividends and interest received"),
            Line(BrokerageValueBridgeLineKind.FeesAndInterestCharged, "Fees and interest charged"),
            Line(BrokerageValueBridgeLineKind.OtherCash, "Other or unclassified cash")
        };
        // Purchases and sales swap cash for holdings at the traded price, so they leave the value
        // unchanged. Their cash is therefore not a line: it would be reversed inside the remainder.
        lines.Add(new(BrokerageValueBridgeLineKind.Remainder, "Price movement and unrecorded activity",
            closingValue - openingValue - lines.Sum(static line => line.Amount),
            rows[BrokerageValueBridgeLineKind.Remainder].Select(ToBridgeEntry).ToArray()));

        var notes = new List<string>
        {
            "The last line is what the recorded cash does not explain. It includes price changes, transfers of holdings, and trades that had not settled on either date.",
            "Buying or selling swaps cash for holdings, so it is not a line of its own."
        };
        var openingDayRows = entries.Length - rows.Sum(static group => group.Count());
        if (openingDayRows > 0)
            notes.Add($"Balances are taken as end of day. {openingDayRows} cash row(s) dated on the opening date are treated as already in the opening value.");
        if (lines[3].Entries.Count > 0)
            notes.Add("The broker did not say what the other cash was for. If any of it paid for a trade, the opposite amount is in the last line.");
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
        "Trade" or "Option Premium" => BrokerageValueBridgeLineKind.Remainder,
        _ => BrokerageValueBridgeLineKind.OtherCash
    };

    private static BrokerageValueBridgeEntryDto ToBridgeEntry(BrokerageCashFlowEntryDto entry)
        => new(entry.TransactionId, entry.TransactionType, entry.Category, entry.Amount, entry.PostedAt, entry.Symbol, entry.Description);

    private static DateOnly[] NearestDates(DateOnly[] recorded, DateOnly requested, List<string> reasons)
    {
        var nearest = recorded.Where(date => date < requested).TakeLast(1)
            .Concat(recorded.Where(date => date > requested).Take(1)).ToArray();
        reasons.Add($"No balance is recorded for {IsoDate(requested)}. " + (nearest.Length == 0
            ? "No other balance is recorded for this account."
            : $"The nearest recorded {(nearest.Length == 1 ? "date is" : "dates are")} {string.Join(" and ", nearest.Select(IsoDate))}."));
        return nearest;
    }

    private static string IsoDate(DateOnly date) => date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
}
