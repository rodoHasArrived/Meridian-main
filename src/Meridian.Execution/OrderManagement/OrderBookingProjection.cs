using System.Globalization;
using Meridian.Contracts.Workstation;
using Meridian.Execution.Events;
using Meridian.Execution.Sdk;
using Meridian.Execution.Services;
using Meridian.Storage.Ledger;

namespace Meridian.Execution.OrderManagement;

/// <summary>
/// What was read from one ledger book and its posting handoff for one order. The reader must have
/// authorized the caller for the book first; this type carries no authority.
/// </summary>
/// <param name="LedgerBookId">The ledger book that was read; empty when none was.</param>
/// <param name="Postings">The journals posted from the order or its fills.</param>
/// <param name="HeldFills">Fills the handoff still holds; null when it could not be read.</param>
public sealed record OrderBookingEvidence(
    Guid LedgerBookId,
    IReadOnlyList<LedgerExecutionPosting> Postings,
    IReadOnlyList<TradeFillAccountingHandoffFill>? HeldFills)
{
    /// <summary>Why the ledger was not read, in words; null when it was.</summary>
    public string? NotCheckedReason { get; private init; }

    /// <summary>The ledger was not or could not be read. Says so, and claims nothing about booking.</summary>
    public static OrderBookingEvidence NotChecked(string reason) => new(Guid.Empty, [], null) { NotCheckedReason = reason };
}

/// <summary>
/// Projects each fill of one order into its booking state. <c>Booked</c> needs a posted entry that is
/// still in effect. A fill nothing was found for reads as not booked only when every place that could
/// hold it was read; otherwise it reads as not checked.
/// </summary>
public static class OrderBookingProjection
{
    /// <summary>The most fills looked up in the ledger one by one. Above it the booking is not checked.</summary>
    public const int MaxFills = 50;

    // The journals that book the trade itself. Commission, fees, interest and collateral are posted
    // beside it and do not book the fill on their own.
    private static readonly HashSet<string> TradeActivities =
        new(["trade-fill", "trade-variation-margin", "execution.trade-fill"], StringComparer.OrdinalIgnoreCase);

    /// <summary>One retained execution. The id is the one the posting handoff uses, when it can be derived.</summary>
    public sealed record RetainedFill(Guid? FillId, decimal Quantity);

    /// <summary>
    /// The order's executions as stream reports retain them, each at its own increment, because broker
    /// reports carry cumulative quantities. Empty when only broker activity or a status is retained.
    /// </summary>
    public static IReadOnlyList<RetainedFill> RetainedFills(JournalOrder order)
    {
        ArgumentNullException.ThrowIfNull(order);
        var fills = new List<RetainedFill>();
        var cumulative = 0m;
        foreach (var report in order.Events
            .Where(static entry => entry.Report?.ReportType is ExecutionReportType.Fill or ExecutionReportType.PartialFill)
            .OrderBy(static entry => entry.Report!.FilledQuantity)
            .Select(static entry => entry.Report!))
        {
            var increment = report.FilledQuantity - cumulative;
            if (increment <= 0m)
                continue;
            // Without a broker execution id the identity includes the increment and its own price. A
            // cumulative average is not that price, so no id is derived from it.
            var identified = !string.IsNullOrWhiteSpace(report.ExecutionId) || cumulative == 0m || !report.FillPriceIsCumulativeAverage;
            fills.Add(new(identified ? PaperSessionFillRecord.ComputeCanonicalFillId(report with { FilledQuantity = increment }) : null, increment));
            cumulative = report.FilledQuantity;
        }
        return fills;
    }

    internal static (OrderTimelineStepDto Step, OrderBookingDto? Booking) Project(JournalOrder order, OrderBookingEvidence? evidence)
    {
        if (order.FilledQuantity <= 0m)
            return (Step("NotApplicable", "No fill is kept here, so there is nothing to book yet."), null);
        if (evidence is null)
            return (Step("NotChecked", "The ledger was not read for this order."), null);
        if (evidence.NotCheckedReason is { } reason)
            return (Step("NotChecked", reason), null);

        var account = order.AccountId.ToString("D");
        var retained = RetainedFills(order);
        var retainedById = retained.Where(static fill => fill.FillId.HasValue)
            .GroupBy(static fill => fill.FillId!.Value).ToDictionary(static group => group.Key, static group => group.Sum(fill => fill.Quantity));

        // Order ids are chosen by clients and can repeat. A record that names another account is not this
        // order's. One that names no account counts only when it is one of this order's own fill ids.
        var unattributed = false;
        bool BelongsHere(string? recordedAccount, Guid? fillId)
        {
            if (!string.IsNullOrWhiteSpace(recordedAccount))
                return string.Equals(recordedAccount.Trim(), account, StringComparison.OrdinalIgnoreCase);
            if (fillId is { } id && retainedById.ContainsKey(id))
                return true;
            unattributed = true;
            return false;
        }

        var postings = evidence.Postings
            .Where(posting => posting.Record.Entry.Metadata is { FillId: not null } metadata && BelongsHere(metadata.FinancialAccountId, metadata.FillId))
            .ToLookup(static posting => posting.Record.Entry.Metadata.FillId!.Value);
        var held = (evidence.HeldFills ?? [])
            .Where(fill => string.Equals(fill.OrderId, order.OrderId, StringComparison.Ordinal) || retainedById.ContainsKey(fill.FillId))
            .Where(fill => BelongsHere(fill.FinancialAccountId, fill.FillId))
            .GroupBy(static fill => fill.FillId)
            .ToDictionary(static group => group.Key, static group => group.OrderBy(static fill => fill.Failure is null).First());

        var rows = new List<(OrderFillBookingDto Row, decimal? Quantity)>();
        foreach (var fillId in postings.Select(static group => group.Key).Concat(held.Keys).Distinct())
        {
            var entries = postings[fillId].OrderBy(static posting => posting.Record.CreatedAt).ToArray();
            var handoff = held.GetValueOrDefault(fillId);
            var quantity = handoff?.Quantity
                ?? (retainedById.TryGetValue(fillId, out var filled) ? filled : entries.Select(PostedQuantity).FirstOrDefault(static value => value.HasValue));
            var (status, detail) = Judge(entries, handoff);
            rows.Add((new(fillId, quantity is { } known ? Exact(known) : "unknown", status, detail,
                entries.Select(static posting => new OrderFillPostedEntryDto(posting.Record.Entry.JournalEntryId, posting.Record.PeriodId,
                    posting.Record.CreatedAt, posting.ReversedBy)).ToArray()), quantity));
        }

        var quantified = rows.All(static row => row.Quantity.HasValue);
        var remainder = order.FilledQuantity - rows.Sum(static row => row.Quantity ?? 0m);
        var consistent = quantified && remainder >= 0m;
        if (consistent && remainder > 0m)
        {
            var unmatched = retained.Where(fill => fill.FillId is not { } id || rows.All(row => row.Row.FillId != id)).ToArray();
            var identified = unmatched.Length > 0 && unmatched.All(static fill => fill.FillId.HasValue)
                && unmatched.Sum(static fill => fill.Quantity) == remainder;
            var gap = evidence.HeldFills is null ? "The queue of fills waiting to be posted could not be read, so this fill may still be in it."
                : unattributed ? "A posting names this order but records no account, so it could not be matched."
                : !identified ? "The individual fills are not kept here, so they could not be looked up in the ledger."
                : null;
            foreach (var fill in identified ? unmatched : [new RetainedFill(null, remainder)])
            {
                rows.Add((new(fill.FillId, Exact(fill.Quantity), gap is null ? "NotBooked" : "NotChecked",
                    gap ?? "No posted entry, waiting posting or failed posting was found for this fill.", []), fill.Quantity));
            }
        }

        var booked = rows.Where(static row => row.Row.Status == "Booked").Sum(static row => row.Quantity ?? 0m);
        var complete = consistent && rows.All(static row => row.Row.Status != "NotChecked");
        decimal? unbooked = complete ? order.FilledQuantity - booked : null;
        var booking = new OrderBookingDto(evidence.LedgerBookId, Exact(booked), unbooked is { } open ? Exact(open) : null,
            rows.Select(static row => row.Row).ToArray());

        bool Any(string status) => rows.Any(row => row.Row.Status == status);
        var total = $"{Exact(booked)} of {Exact(order.FilledQuantity)} booked.";
        var stage = !consistent ? "NotChecked" : Any("Failed") ? "Failed" : !complete ? "NotChecked"
            : Any("NotBooked") ? "NotRecorded" : Any("HandedOff") ? "InProgress" : "Recorded";
        var explanation = !consistent
            ? $"The ledger and this order do not agree on the filled quantity ({Exact(order.FilledQuantity)} kept here). Compare them in Accounting."
            : unbooked is null ? $"{total} The rest could not be checked."
            : unbooked == 0m ? total
            : $"{total} {Exact(unbooked.Value)} not booked.";
        DateTimeOffset? at = stage == "Recorded"
            ? evidence.Postings.Where(posting => posting.Record.Entry.Metadata.FillId is { } id && rows.Any(row => row.Row.FillId == id))
                .Max(static posting => (DateTimeOffset?)posting.Record.CreatedAt)
            : null;
        return (new("Booking", stage, at, explanation, []), booking);
    }

    private static (string Status, string Detail) Judge(IReadOnlyList<LedgerExecutionPosting> entries, TradeFillAccountingHandoffFill? handoff)
    {
        var trades = entries.Where(static posting => TradeActivities.Contains(posting.Record.Entry.Metadata.ActivityType ?? string.Empty)).ToArray();
        var inEffect = trades.Any(static posting => posting.ReversedBy is null);
        // While the handoff holds the fill, posting is not finished even if its first entry is there.
        if (handoff is { Failure: { } failure })
        {
            var held = handoff.Stage == TradeFillAccountingHandoffStage.PublisherAcceptance
                ? "Not accepted for posting; it is tried again when the host restarts."
                : "Posting failed and is tried again automatically.";
            return ("Failed", $"{held} {(inEffect ? "Part of it is posted. " : string.Empty)}Reason: {failure}");
        }
        if (handoff is not null)
            return ("HandedOff", inEffect ? "Part of it is posted; the rest is waiting to be posted." : "Accepted for posting. Not posted yet.");
        if (inEffect)
            return ("Booked", "Posted to the ledger.");
        return ("NotBooked", trades.Length > 0 ? "The posted entry was reversed." : "Only a charge is posted for this fill, not the trade.");
    }

    private static decimal? PostedQuantity(LedgerExecutionPosting posting)
    {
        var tags = posting.Record.Entry.Metadata.Tags;
        return tags is not null && (tags.TryGetValue("tradeFill.quantity", out var text) || tags.TryGetValue("quantity", out text))
            && decimal.TryParse(text, NumberStyles.Number, CultureInfo.InvariantCulture, out var quantity) && quantity != 0m
                ? Math.Abs(quantity) : null;
    }

    private static OrderTimelineStepDto Step(string status, string detail) => new("Booking", status, null, detail, []);

    private static string Exact(decimal value) => value.ToString("G29", CultureInfo.InvariantCulture);
}
