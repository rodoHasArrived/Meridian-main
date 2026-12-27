using Meridian.Contracts.FundStructure;

namespace Meridian.PortfolioRecords.FundAccounts;

/// <summary>Two or more retained batches claim the same highest revision for a statement.</summary>
public sealed record BankStatementConflict(DateOnly StatementDate, int Revision, IReadOnlyList<Guid> BatchIds);

/// <summary>Selected bank activity and the latest date evidenced by a booking or complete statement.</summary>
public sealed record BankBookingSelection(
    IReadOnlyList<BankStatementLineDto> Lines, DateOnly? ObservedThrough, int ExcludedLineCount);

/// <summary>Selects a statement closing balance from retained source authority, never receipt order or row IDs.</summary>
public static class BankStatementClosingBalanceAuthority
{
    /// <summary>Selects statement evidence by its retained header date, with a fallback for legacy rows without headers.</summary>
    public static IEnumerable<BankStatementLineDto> ForStatementDate(IEnumerable<BankStatementLineDto> lines, DateOnly asOfDate) =>
        lines.Where(line => (line.StatementAsOfDate ?? line.TransactionDate) == asOfDate);

    /// <summary>
    /// The latest statement date and highest declared revision supersede earlier statements; transaction-feed
    /// deltas never supply or displace a balance. Within a statement, source line sequence selects the final
    /// running balance, including backdated entries.
    /// Conflicting evidence without sufficient authority remains unavailable.
    /// </summary>
    public static decimal? SelectClosingBalance(IEnumerable<BankStatementLineDto> lines, string? currency = null, DateOnly? throughValueDate = null)
    {
        // Balance authority comes from complete statements only. Transaction-feed deliveries carry no
        // running balance, so a later feed date must not displace the latest statement's balance.
        var selected = SelectLatestStatement(lines.Where(static line => line.IsTransactionFeed != true));
        return selected is null ? null : SelectWithinStatement(selected
            .Where(line => currency is null || string.Equals(line.Currency, currency, StringComparison.OrdinalIgnoreCase))
            .Where(line => throughValueDate is null || line.ValueDate <= throughValueDate));
    }

    /// <summary>
    /// Projects one complete, highest-revision batch per account/header date; competing statement batches
    /// remain unavailable. Transaction-feed deltas are additive and apply only outside the span a complete
    /// statement covers.
    /// </summary>
    public static IReadOnlyList<BankStatementLineDto>? SelectAuthoritativeLines(
        IEnumerable<BankStatementLineDto> lines, string? currency = null, DateOnly? fromValueDate = null, DateOnly? throughValueDate = null)
        => SelectLines(lines, line => (currency is null || string.Equals(line.Currency, currency, StringComparison.OrdinalIgnoreCase))
            && (fromValueDate is null || line.ValueDate >= fromValueDate)
            && (throughValueDate is null || line.ValueDate <= throughValueDate), out _, default);

    /// <summary>
    /// Selects one account's movements by booking date. Supply the full history so a replacement
    /// that moved a row outside the window still supersedes the original. A conflict affecting
    /// the window withholds the result, including otherwise usable feed rows.
    /// </summary>
    public static BankBookingSelection? SelectBookedLines(
        IReadOnlyList<BankStatementLineDto> lines, DateOnly from, DateOnly through,
        out BankStatementConflict? conflict, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        ArgumentOutOfRangeException.ThrowIfGreaterThan(from, through);
        bool InWindow(BankStatementLineDto line) => line.TransactionDate >= from && line.TransactionDate <= through;

        // Feed rows cannot supersede one another. Limit them early, but retain whole statements.
        // Compare currency as the transfer matcher does, without rewriting the retained rows.
        var candidates = lines.Where(line => line.IsTransactionFeed != true || InWindow(line))
            .Select(static line => line.Currency is { } code && code.Trim() != code
                ? line with { Currency = code.Trim() }
                : line);
        // A complete statement can cover the window even if its only booking is earlier.
        // Feed delivery dates and legacy value dates cannot establish that coverage.
        var selected = SelectLines(candidates, line => InWindow(line) ||
            (line.IsTransactionFeed != true && line.TransactionDate < from && line.StatementAsOfDate >= from),
            out conflict, ct);
        if (selected is null)
            return null;

        var booked = selected.Where(InWindow).ToArray();
        var latestBooking = booked.Max(static line => (DateOnly?)line.TransactionDate);
        var latestStatement = selected.Where(static line => line.IsTransactionFeed != true)
            .Max(static line => line.StatementAsOfDate);
        var observedThrough = latestBooking is null || latestStatement > latestBooking ? latestStatement : latestBooking;
        return new(booked, observedThrough, lines.Count(InWindow) - booked.Length);
    }

    private static IReadOnlyList<BankStatementLineDto>? SelectLines(
        IEnumerable<BankStatementLineDto> lines, Func<BankStatementLineDto, bool> relevantLine,
        out BankStatementConflict? conflict, CancellationToken ct)
    {
        conflict = null;
        var all = lines.ToArray();
        var feeds = all.Where(static line => line.IsTransactionFeed == true).ToArray();
        var relevantFeeds = feeds.Where(relevantLine).ToArray();
        var selected = new List<BankStatementLineDto>();
        // A complete statement lists every transaction from its earliest one through its header date, so
        // it supersedes the feed deltas posted in that span: a monthly statement dated the 31st contains the
        // 8th's transaction that a feed also delivered. A feed delivery's own header date is only the latest
        // date it happened to carry, so a feed transaction is placed by the date it posted on.
        var covered = new List<(Guid AccountId, string Currency, DateOnly From, DateOnly Through)>();
        foreach (var group in all.Where(static line => line.IsTransactionFeed != true)
                     .GroupBy(static line => (line.AccountId, line.StatementDate)))
        {
            ct.ThrowIfCancellationRequested();
            var revision = group.Max(static line => line.StatementRevision ?? 0);
            var candidates = group.Where(line => (line.StatementRevision ?? 0) == revision).ToArray();
            // Each possible batch establishes coverage only for currencies it actually retains.
            // Do not union competing batches into a fabricated authoritative statement period.
            var possibleSpans = candidates.GroupBy(static line => (line.BatchId, line.Currency))
                .Select(batch => (group.Key.AccountId, batch.Key.Currency,
                    From: batch.Min(static line => line.TransactionDate) < group.Key.StatementDate
                        ? batch.Min(static line => line.TransactionDate) : group.Key.StatementDate,
                    Through: group.Key.StatementDate)).ToArray();
            var relevant = candidates.Any(relevantLine)
                || relevantFeeds.Any(line => possibleSpans.Any(span => Covers(span, line)));
            if (!relevant)
                continue;
            var batches = candidates.Select(static line => line.BatchId).Distinct().ToArray();
            if (batches.Length != 1)
            {
                if (conflict is null || group.Key.StatementDate > conflict.StatementDate)
                    conflict = new(group.Key.StatementDate, revision, batches.Order().ToArray());
                continue;
            }
            selected.AddRange(candidates);
            covered.AddRange(possibleSpans);
        }
        // Feed deliveries are deltas, and each transaction is retained once by its line identity.
        if (conflict is not null)
            return null;
        selected.AddRange(feeds.Where(line => !covered.Any(span => Covers(span, line))));
        return selected;

        static bool Covers((Guid AccountId, string Currency, DateOnly From, DateOnly Through) span, BankStatementLineDto line) =>
            span.AccountId == line.AccountId && string.Equals(span.Currency, line.Currency, StringComparison.OrdinalIgnoreCase)
            && line.TransactionDate >= span.From && line.TransactionDate <= span.Through;
    }

    /// <summary>The latest retained header date, including when competing batches prevent selecting a balance.</summary>
    public static DateOnly? LatestStatementDate(IEnumerable<BankStatementLineDto> lines) =>
        lines.Select(static line => (DateOnly?)line.StatementDate).Max();

    /// <summary>The final source row from the authoritative latest statement, or unavailable when its order is ambiguous.</summary>
    public static BankStatementLineDto? SelectLatestLine(IEnumerable<BankStatementLineDto> lines, string? currency = null)
    {
        var statement = SelectLatestStatement(lines);
        if (statement is null)
            return null;
        var candidates = statement.Where(line => currency is null || string.Equals(line.Currency, currency, StringComparison.OrdinalIgnoreCase)).ToArray();
        if (candidates.Length == 0)
            return null;
        // Each delivery numbers its rows from 1, and additive feed batches share a date, so a source
        // sequence orders rows only within one batch. Across batches the value date decides, and a
        // tie stays unavailable rather than comparing unrelated ordinals.
        if (candidates.All(static line => line.LineSequence.HasValue)
            && candidates.Select(static line => line.BatchId).Distinct().Count() == 1)
        {
            var sequence = candidates.Max(static line => line.LineSequence);
            candidates = candidates.Where(line => line.LineSequence == sequence).ToArray();
        }
        else
        {
            var valueDate = candidates.Max(static line => line.ValueDate);
            candidates = candidates.Where(line => line.ValueDate == valueDate).ToArray();
        }
        return candidates.Length == 1 ? candidates[0] : null;
    }

    private static IReadOnlyList<BankStatementLineDto>? SelectLatestStatement(IEnumerable<BankStatementLineDto> lines)
    {
        var candidates = lines.ToArray();
        var statementDate = LatestStatementDate(candidates);
        return statementDate is null ? [] : SelectAuthoritativeLines(candidates.Where(line => line.StatementDate == statementDate));
    }

    private static decimal? SelectWithinStatement(IEnumerable<BankStatementLineDto> lines)
    {
        var candidates = lines.Where(static line => line.ClosingBalance.HasValue).ToArray();
        if (candidates.Length == 0)
        {
            return null;
        }

        // Running balances follow the statement's order even when the last row has an earlier value date.
        if (candidates.All(static line => line.LineSequence.HasValue))
        {
            var sequence = candidates.Max(static line => line.LineSequence!.Value);
            candidates = candidates.Where(line => line.LineSequence == sequence).ToArray();
        }
        else
        {
            // Historical rows without an ordinal can only establish an unambiguous dated balance.
            var valueDate = candidates.Max(static line => line.ValueDate);
            candidates = candidates.Where(line => line.ValueDate == valueDate).ToArray();
        }

        var balances = candidates.Select(static line => line.ClosingBalance!.Value).Distinct().ToArray();
        return balances.Length == 1 ? balances[0] : null;
    }
}
