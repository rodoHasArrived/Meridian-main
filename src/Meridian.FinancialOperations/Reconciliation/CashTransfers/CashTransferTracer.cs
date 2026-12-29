using System.Globalization;
using Meridian.Contracts.FundStructure;
using Meridian.Contracts.Workstation;

namespace Meridian.FinancialOperations.Reconciliation.CashTransfers;

/// <summary>Which retained record a cash movement was read from.</summary>
public enum CashMovementSource
{
    /// <summary>Bank statement lines kept with the fund account (bank feeds, uploads, aggregator sync).</summary>
    BankStatementLines = 0,

    /// <summary>Canonical evidence retained by a statement connector import.</summary>
    StatementEvidence = 1,

    /// <summary>Cash activity a live brokerage sync retained for the fund account.</summary>
    BrokerageSync = 2
}

/// <summary>
/// One cash movement an institution reported on one fund account, signed as reported: positive
/// is cash into the account.
/// </summary>
/// <param name="SourceGroup">
/// The delivery the row came from (a statement batch, an evidence file). The same movement
/// usually appears in several overlapping deliveries; rows are counted once across them.
/// </param>
/// <param name="DeclaredTransfer">
/// The institution itself typed the movement as a deposit, withdrawal, transfer or journal.
/// </param>
/// <param name="ExternalId">The institution's own id for the movement, when it supplied one.</param>
public sealed record CashMovementObservation(
    Guid FundAccountId,
    CashMovementSource Source,
    string SourceGroup,
    DateOnly BookingDate,
    DateOnly? ValueDate,
    decimal Amount,
    string? Currency,
    bool DeclaredTransfer,
    string? ExternalId = null,
    string? TypeLabel = null,
    string? Reference = null,
    string? Description = null)
{
    internal string? BankEvidence { get; init; }

    /// <summary>
    /// A cash transaction retained by live brokerage sync, when its type says it is a deposit,
    /// withdrawal, transfer or journal of cash; <c>null</c> for anything else (interest,
    /// dividends, fees, and any row that names a security).
    /// </summary>
    public static CashMovementObservation? FromBrokerageSync(Guid fundAccountId, FundAccountBrokerageCashTransactionDto transaction)
    {
        ArgumentNullException.ThrowIfNull(transaction);
        if (!string.IsNullOrWhiteSpace(transaction.Symbol) ||
            !BrokerCashTransferTypes.TryClassify(transaction.TransactionType, out var typeLabel))
        {
            return null;
        }

        return new CashMovementObservation(
            fundAccountId,
            CashMovementSource.BrokerageSync,
            "brokerage-sync",
            DateOnly.FromDateTime(transaction.PostedAt.DateTime),
            ValueDate: null,
            transaction.Amount,
            transaction.Currency,
            DeclaredTransfer: true,
            ExternalId: string.IsNullOrWhiteSpace(transaction.TransactionId) ? null : transaction.TransactionId.Trim(),
            TypeLabel: typeLabel,
            Reference: null,
            Description: string.IsNullOrWhiteSpace(transaction.Description) ? null : transaction.Description.Trim());
    }

    /// <summary>
    /// A retained bank statement line as an untyped movement. Banks do not say which lines are
    /// transfers to the holder's own accounts, so a line is never a declared transfer.
    /// </summary>
    public static CashMovementObservation FromBankStatementLine(BankStatementLineDto line)
    {
        ArgumentNullException.ThrowIfNull(line);
        return new CashMovementObservation(
            line.AccountId,
            CashMovementSource.BankStatementLines,
            line.BatchId.ToString("N"),
            line.TransactionDate,
            line.ValueDate,
            line.Amount,
            line.Currency,
            DeclaredTransfer: false,
            ExternalId: string.IsNullOrWhiteSpace(line.Reference) ? null : line.Reference.Trim(),
            TypeLabel: string.IsNullOrWhiteSpace(line.TransactionType) ? null : line.TransactionType.Trim(),
            Reference: string.IsNullOrWhiteSpace(line.Reference) ? null : line.Reference.Trim(),
            Description: string.IsNullOrWhiteSpace(line.Description) ? null : line.Description.Trim())
        {
            BankEvidence = line.IsTransactionFeed == true
                ? $"Bank transaction feed batch {line.BatchId:N}"
                : FormattableString.Invariant($"Bank statement batch {line.BatchId:N}, statement {line.StatementDate:yyyy-MM-dd}, revision {line.StatementRevision?.ToString(CultureInfo.InvariantCulture) ?? "undeclared"}")
        };
    }
}

/// <summary>
/// A fund account transfers may be traced between. <see cref="ObservedThrough"/> is the latest
/// date a retained statement or balance speaks for; the tracer extends it to the account's latest
/// movement.
/// </summary>
public sealed record CashTransferTraceAccount(
    Guid FundAccountId,
    Guid FundId,
    string DisplayName,
    string AccountType,
    string? Institution,
    DateOnly? ObservedThrough = null)
{
    public CashTransferBankConflictDto? BankConflict { get; init; }
    public int BankStatementLineCount { get; init; }
    public int BankFeedLineCount { get; init; }
    public int ExcludedBankLineCount { get; init; }
}

/// <param name="AsOfDate">The date the in-transit position is stated at.</param>
/// <param name="WindowDays">Most calendar days allowed between the booking dates of two legs.</param>
/// <param name="LookbackDays">How far before the as-of date transfers are listed.</param>
public sealed record CashTransferTraceOptions(DateOnly AsOfDate, int WindowDays = CashTransferTracer.DefaultWindowDays, int LookbackDays = CashTransferTracer.DefaultLookbackDays);

/// <summary>
/// Pairs the outflow one institution reported with the inflow another reported, for transfers
/// between a fund's own accounts.
/// <para>
/// <b>What may pair.</b> Two movements pair only when they are in different accounts of the same
/// fund, in the same currency, of exactly equal and opposite amount, booked within the window of
/// each other, and at least one of them was typed as a transfer by its institution. Two untyped
/// bank lines never pair: equal and opposite amounts in two bank accounts are not evidence of a
/// transfer.
/// </para>
/// <para>
/// <b>Never guessed.</b> When several pairings fit, nothing is paired and each typed leg is
/// reported as ambiguous. The one exception is the same transfer repeated between the same two
/// accounts with as many debits as credits, which pairs in date order and says so.
/// A movement with no stated currency is counted and left out; it is never assumed to be in the
/// account's currency.
/// </para>
/// <para>
/// <b>Read only.</b> The result is a statement about external observations. It posts nothing and
/// decides no reconciliation break.
/// </para>
/// </summary>
public static class CashTransferTracer
{
    public const int DefaultWindowDays = 5;
    public const int MaxWindowDays = 30;
    public const int DefaultLookbackDays = 60;
    public const int MaxLookbackDays = 366;
    public static readonly DateOnly MinAsOfDate = new(1990, 1, 1);
    public static readonly DateOnly MaxAsOfDate = new(2200, 1, 1);

    public static CashTransferTraceDto Trace(
        IReadOnlyList<CashTransferTraceAccount> accounts,
        IReadOnlyList<CashMovementObservation> movements,
        CashTransferTraceOptions options,
        DateTimeOffset generatedAtUtc,
        int unattributedEvidenceEvents = 0)
    {
        ArgumentNullException.ThrowIfNull(accounts);
        ArgumentNullException.ThrowIfNull(movements);
        ArgumentNullException.ThrowIfNull(options);
        if (options.WindowDays is < 1 or > MaxWindowDays)
            throw new ArgumentOutOfRangeException(nameof(options), $"The matching window must be between 1 and {MaxWindowDays} days.");
        if (options.LookbackDays is < 1 or > MaxLookbackDays)
            throw new ArgumentOutOfRangeException(nameof(options), $"The lookback must be between 1 and {MaxLookbackDays} days.");

        if (options.AsOfDate < MinAsOfDate || options.AsOfDate > MaxAsOfDate)
            throw new ArgumentOutOfRangeException(nameof(options), "The as-of date is outside the supported range.");

        var asOf = options.AsOfDate;
        var window = options.WindowDays;
        var from = asOf.AddDays(-options.LookbackDays);
        var earliest = from.AddDays(-window);
        var latest = asOf.AddDays(window);

        // Removing just the disputed account can turn an ambiguous match into a false unique
        // pair between two other accounts. Withhold the whole matching population for that fund.
        var conflicts = accounts.Where(static account => account.BankConflict is not null)
            .OrderBy(static account => account.FundAccountId)
            .ToArray();
        var withheld = conflicts.Select(static account => account.FundId).ToHashSet();
        var accountsById = new Dictionary<Guid, CashTransferTraceAccount>();
        foreach (var account in accounts)
        {
            if (!withheld.Contains(account.FundId))
                accountsById.TryAdd(account.FundAccountId, account);
        }

        var observedThrough = accountsById.Values
            .Where(static account => account.ObservedThrough.HasValue)
            .ToDictionary(static account => account.FundAccountId, static account => account.ObservedThrough!.Value);
        var known = new List<CashMovementObservation>(movements.Count);
        foreach (var movement in movements)
        {
            if (!accountsById.ContainsKey(movement.FundAccountId))
                continue;

            if (!observedThrough.TryGetValue(movement.FundAccountId, out var seen) || movement.BookingDate > seen)
                observedThrough[movement.FundAccountId] = movement.BookingDate;
            known.Add(movement with { Currency = string.IsNullOrWhiteSpace(movement.Currency) ? null : movement.Currency.Trim().ToUpperInvariant() });
        }

        // Counted once first, filtered second: a movement restated in a newer delivery (to another
        // date, to zero, without a currency) must not leave its older copy behind to be paired.
        var withoutCurrency = 0;
        var usable = new List<CashMovementObservation>();
        foreach (var movement in Deduplicate(known))
        {
            if (movement.Amount == 0m || movement.BookingDate < earliest || movement.BookingDate > latest)
                continue;

            if (movement.Currency is null)
            {
                withoutCurrency++;
                continue;
            }

            usable.Add(movement);
        }

        var legs = usable
            .OrderBy(static leg => leg.BookingDate)
            .ThenBy(static leg => leg.FundAccountId)
            .ThenBy(static leg => leg.Amount)
            .ThenBy(static leg => leg.ExternalId, StringComparer.Ordinal)
            .ThenBy(static leg => leg.SourceGroup, StringComparer.Ordinal)
            .Select(static (movement, index) => new Leg(index, movement))
            .ToArray();

        // A leg's key must not change when unrelated movements arrive or when the same movement
        // is later read from another source under another id, because a reconciliation case can
        // be raised against it. The key is what the movement is (account, date, amount, currency)
        // and its position among identical movements, never an institution id.
        var occurrences = new Dictionary<(Guid, DateOnly, decimal, string?), int>();
        foreach (var leg in legs)
        {
            var content = Content(leg.Movement);
            occurrences.TryGetValue(content, out var seenSoFar);
            leg.Occurrence = seenSoFar + 1;
            occurrences[content] = leg.Occurrence;
        }

        var pairs = new List<(Leg Out, Leg In, bool Sequenced)>();
        var ambiguous = new List<(Leg Leg, int Candidates)>();
        var settled = new HashSet<int>();

        foreach (var bucket in legs.GroupBy(leg => (accountsById[leg.Movement.FundAccountId].FundId, leg.Movement.Currency!, Math.Abs(leg.Movement.Amount))))
        {
            var outs = bucket.Where(static leg => leg.Movement.Amount < 0m).ToArray();
            var ins = bucket.Where(static leg => leg.Movement.Amount > 0m).ToArray();
            if (outs.Length == 0 || ins.Length == 0 || !bucket.Any(static leg => leg.Movement.DeclaredTransfer))
                continue;

            foreach (var component in Components(outs, ins, window))
            {
                var outAccounts = component.Outs.Select(static leg => leg.Movement.FundAccountId).Distinct().Count();
                var inAccounts = component.Ins.Select(static leg => leg.Movement.FundAccountId).Distinct().Count();
                // One sending and one receiving account with as many debits as credits, each
                // within the window of its counterpart in date order: a single transfer, or the
                // same transfer repeated. Anything else (a spare debit that may be an unrelated
                // payment, several accounts on a side) is not decided here.
                if (outAccounts == 1 && inAccounts == 1 && component.Outs.Count == component.Ins.Count &&
                    component.Outs.Zip(component.Ins).All(pair => CanPair(pair.First, pair.Second, window)))
                {
                    var sequenced = component.Outs.Count > 1;
                    foreach (var (outLeg, inLeg) in component.Outs.Zip(component.Ins))
                    {
                        pairs.Add((outLeg, inLeg, sequenced));
                        settled.Add(outLeg.Index);
                        settled.Add(inLeg.Index);
                    }

                    continue;
                }

                foreach (var leg in component.Outs.Concat(component.Ins).Where(static leg => leg.Movement.DeclaredTransfer))
                {
                    var others = leg.Movement.Amount < 0m ? component.Ins : component.Outs;
                    ambiguous.Add((leg, others.Count(other => leg.Movement.Amount < 0m ? CanPair(leg, other, window) : CanPair(other, leg, window))));
                    settled.Add(leg.Index);
                }
            }
        }

        var items = new List<CashTransferTraceItemDto>();
        foreach (var (outLeg, inLeg, sequenced) in pairs)
        {
            var outDate = outLeg.Movement.BookingDate;
            var inDate = inLeg.Movement.BookingDate;
            if ((outDate > asOf && inDate > asOf) || (outDate < from && inDate < from))
                continue;

            var status = outDate <= asOf && inDate <= asOf
                ? CashTransferTraceStatus.Completed
                : outDate <= asOf ? CashTransferTraceStatus.InTransit : CashTransferTraceStatus.ReceivedAhead;
            var note = status switch
            {
                CashTransferTraceStatus.InTransit => $"Out of the sending account by {Iso(asOf)}, into the receiving account on {Iso(inDate)}. Account balances at {Iso(asOf)} leave this cash out.",
                CashTransferTraceStatus.ReceivedAhead => $"Into the receiving account by {Iso(asOf)}, out of the sending account on {Iso(outDate)}. Account balances at {Iso(asOf)} count this cash twice.",
                _ => "Both institutions reported the movement on or before the as-of date."
            };
            if (sequenced)
                note += " One of several equal transfers between these two accounts, paired in date order.";

            items.Add(new CashTransferTraceItemDto(
                TransferKey: $"{LegKey(outLeg)}>{LegKey(inLeg)}",
                Status: status,
                FundId: accountsById[outLeg.Movement.FundAccountId].FundId,
                Currency: outLeg.Movement.Currency!,
                Amount: Math.Abs(outLeg.Movement.Amount),
                Outflow: ToLeg(outLeg, accountsById),
                Inflow: ToLeg(inLeg, accountsById),
                DaysBetweenLegs: inDate.DayNumber - outDate.DayNumber,
                ReferenceAgrees: ReferenceAgrees(outLeg.Movement, inLeg.Movement),
                CandidateCount: null,
                Note: note));
        }

        foreach (var (leg, candidates) in ambiguous)
        {
            if (leg.Movement.BookingDate < from || leg.Movement.BookingDate > asOf)
                continue;

            items.Add(OneSided(
                leg,
                accountsById,
                CashTransferTraceStatus.Ambiguous,
                candidates,
                $"{candidates} movements in other accounts fit this transfer and the evidence does not single one out. Nothing was paired; compare references on the source statements."));
        }

        foreach (var leg in legs)
        {
            if (!leg.Movement.DeclaredTransfer || settled.Contains(leg.Index) ||
                leg.Movement.BookingDate < from || leg.Movement.BookingDate > asOf)
            {
                continue;
            }

            var account = accountsById[leg.Movement.FundAccountId];
            var others = accountsById.Values
                .Where(other => other.FundId == account.FundId && other.FundAccountId != account.FundAccountId)
                .ToArray();
            // An account "lags" when its evidence is recent but stops short of the days the other
            // leg could appear in. An account with no evidence, or none since before the lookback,
            // cannot be checked at all; it is named, and does not hold the leg open forever.
            var needed = leg.Movement.BookingDate.AddDays(window);
            var recentFrom = leg.Movement.BookingDate.AddDays(-options.LookbackDays);
            var lagging = others
                .Where(other => observedThrough.TryGetValue(other.FundAccountId, out var through) && through < needed && through >= recentFrom)
                .ToArray();
            var neverObserved = others.Count(other => !observedThrough.TryGetValue(other.FundAccountId, out var through) || through < recentFrom);

            if (lagging.Length > 0)
            {
                var earliestGap = lagging.Min(other => observedThrough[other.FundAccountId]);
                items.Add(OneSided(
                    leg,
                    accountsById,
                    CashTransferTraceStatus.AwaitingEvidence,
                    null,
                    $"The other leg could appear up to {Iso(needed)}; {Plural(lagging.Length, "account")} of this fund {(lagging.Length == 1 ? "has" : "have")} no evidence past {Iso(earliestGap)} yet."));
                continue;
            }

            var reason = others.Length == 0
                ? "This fund has no other account here to pair with; the other side is outside the accounts Meridian observes."
                : $"No other account of this fund reported the opposite movement within {window} days. The other side may be a party outside these accounts.";
            if (neverObserved > 0)
                reason += $" {Plural(neverObserved, "account")} of this fund {(neverObserved == 1 ? "has" : "have")} no recent cash evidence and could not be checked.";
            items.Add(OneSided(leg, accountsById, CashTransferTraceStatus.NoCounterpartObserved, null, reason));
        }

        var ordered = items
            .OrderBy(static item => StatusOrder(item.Status))
            .ThenByDescending(static item => (item.Outflow ?? item.Inflow)!.BookingDate)
            .ThenBy(static item => item.TransferKey, StringComparer.Ordinal)
            .ToArray();

        var coverage = accountsById.Values
            .OrderBy(static account => account.DisplayName, StringComparer.OrdinalIgnoreCase)
            .ThenBy(static account => account.FundAccountId)
            .Select(account =>
            {
                var own = legs.Where(leg => leg.Movement.FundAccountId == account.FundAccountId).ToArray();
                var untyped = own.FirstOrDefault(static leg => !leg.Movement.DeclaredTransfer);
                return new CashTransferAccountCoverageDto(
                    account.FundAccountId,
                    account.FundId,
                    account.DisplayName,
                    account.AccountType,
                    account.Institution,
                    observedThrough.TryGetValue(account.FundAccountId, out var through) ? through : null,
                    own.Length == 0 ? null : SourceLabel((untyped ?? own[0]).Movement.Source),
                    own.Length,
                    own.Count(static leg => leg.Movement.DeclaredTransfer))
                {
                    BankStatementLineCount = account.BankStatementLineCount,
                    BankFeedLineCount = account.BankFeedLineCount,
                    ExcludedBankLineCount = account.ExcludedBankLineCount
                };
            })
            .ToArray();

        var hasOpen = ordered.Any(static item => item.Status != CashTransferTraceStatus.Completed);
        return new CashTransferTraceDto(
            GeneratedAtUtc: generatedAtUtc,
            AsOfDate: asOf,
            FromDate: from,
            WindowDays: window,
            Transfers: ordered,
            Positions: BuildPositions(ordered),
            Accounts: coverage,
            MovementsWithoutCurrency: withoutCurrency,
            UnattributedEvidenceEvents: unattributedEvidenceEvents,
            AuthorityNote: "These are movements institutions reported, paired by equal amount, currency and date. They are not ledger entries, and a pairing is evidence for review, not a reconciliation decision. The trace uses everything retained today, including evidence received after the as-of date.",
            NextAction: conflicts.Length > 0
                ? "Transfer results exclude funds with competing bank statements. Verify the listed batches, import a corrected higher revision and reload before relying on cash totals."
                : ordered.Length == 0
                ? "No transfers between these accounts were reported in the period. Import broker activity statements to trace deposits and withdrawals."
                : hasOpen
                    ? "Check in-transit and unpaired transfers against the source statements before relying on consolidated cash at this date."
                    : "Every traced transfer has both legs on or before the as-of date.")
        {
            BankConflicts = conflicts.Select(static account => account.BankConflict!).ToArray()
        };
    }

    /// <summary>
    /// Counts each reported movement once across overlapping deliveries and across the two places
    /// a movement can be retained.
    /// </summary>
    private static List<CashMovementObservation> Deduplicate(List<CashMovementObservation> movements)
    {
        var result = new List<CashMovementObservation>(movements.Count);

        // Typed events carry the institution's own event id. One per account and id; the first
        // copy in input order is kept, so callers that supply the newest delivery first get the
        // newest restatement.
        var typed = OncePerDelivery(
                movements.Where(static movement => movement.DeclaredTransfer),
                static movement => (movement.FundAccountId, movement.ExternalId!.Trim()))
            // A broker event can be retained by a statement import and by live sync under
            // different ids. For one account, date, amount and currency, the source that reports
            // more of it is the one counted, never the sum.
            .GroupBy(static movement => Content(movement))
            .SelectMany(static same => same
                .GroupBy(static movement => movement.Source)
                .OrderByDescending(static group => group.Count())
                .ThenBy(static group => group.Key)
                .First())
            .ToList();
        result.AddRange(typed);

        // Untyped lines: a bank reference is free text and can repeat ("SWEEP"), so a line is
        // identified by its reference together with its date, amount and currency. The same line
        // can be retained as a bank line and inside an imported statement; whichever source
        // reports more of it is the one counted, never the sum.
        var typedByContent = typed
            .GroupBy(static movement => Content(movement))
            .ToDictionary(static group => group.Key, static group => group.Count());
        var untyped = movements.Where(static movement => !movement.DeclaredTransfer).ToArray();
        var perSource = new[] { CashMovementSource.BankStatementLines, CashMovementSource.StatementEvidence }
            .Select(source => OncePerDelivery(
                    untyped.Where(movement => movement.Source == source),
                    static movement => (movement.FundAccountId, movement.ExternalId!.Trim(), movement.BookingDate, movement.Amount, movement.Currency))
                .ToLookup(static movement => Content(movement)))
            .ToArray();
        foreach (var content in perSource.SelectMany(static lookup => lookup.Select(static group => group.Key)).Distinct())
        {
            // A typed event on the same account for the same date, amount and currency is the same
            // movement, already counted above.
            var fullest = perSource.Select(lookup => lookup[content].ToArray()).MaxBy(static rows => rows.Length)!;
            typedByContent.TryGetValue(content, out var alreadyTyped);
            result.AddRange(fullest.Skip(alreadyTyped));
        }

        return result;
    }

    /// <summary>
    /// Rows with an id are kept once per key. Rows without one are kept as many times as the
    /// fullest single delivery reported them: overlapping deliveries repeat a row, while two real
    /// movements of the same amount on the same day appear twice inside one delivery.
    /// </summary>
    private static List<CashMovementObservation> OncePerDelivery<TKey>(
        IEnumerable<CashMovementObservation> movements,
        Func<CashMovementObservation, TKey> identity)
        where TKey : notnull
    {
        var kept = new List<CashMovementObservation>();
        var seen = new HashSet<TKey>();
        var unidentified = new List<CashMovementObservation>();
        foreach (var movement in movements)
        {
            if (string.IsNullOrWhiteSpace(movement.ExternalId))
                unidentified.Add(movement);
            else if (seen.Add(identity(movement)))
                kept.Add(movement);
        }

        foreach (var same in unidentified.GroupBy(static movement => Content(movement)))
        {
            kept.AddRange(same
                .GroupBy(static movement => movement.SourceGroup, StringComparer.Ordinal)
                .OrderByDescending(static group => group.Count())
                .ThenBy(static group => group.Key, StringComparer.Ordinal)
                .First());
        }

        return kept;
    }

    private static (Guid Account, DateOnly Date, decimal Amount, string? Currency) Content(CashMovementObservation movement)
        => (movement.FundAccountId, movement.BookingDate, movement.Amount, movement.Currency);

    private static bool CanPair(Leg outLeg, Leg inLeg, int window)
        => outLeg.Movement.FundAccountId != inLeg.Movement.FundAccountId
           && (outLeg.Movement.DeclaredTransfer || inLeg.Movement.DeclaredTransfer)
           && Math.Abs(inLeg.Movement.BookingDate.DayNumber - outLeg.Movement.BookingDate.DayNumber) <= window;

    /// <summary>Groups of legs connected, directly or through other legs, by a possible pairing.</summary>
    private static IEnumerable<(List<Leg> Outs, List<Leg> Ins)> Components(Leg[] outs, Leg[] ins, int window)
    {
        var parent = Enumerable.Range(0, outs.Length + ins.Length).ToArray();
        var linked = new bool[parent.Length];
        int Find(int node)
        {
            while (parent[node] != node)
                node = parent[node] = parent[parent[node]];
            return node;
        }

        for (var o = 0; o < outs.Length; o++)
        {
            for (var i = 0; i < ins.Length; i++)
            {
                if (!CanPair(outs[o], ins[i], window))
                    continue;

                linked[o] = linked[outs.Length + i] = true;
                parent[Find(o)] = Find(outs.Length + i);
            }
        }

        var groups = new SortedDictionary<int, (List<Leg> Outs, List<Leg> Ins)>();
        for (var node = 0; node < parent.Length; node++)
        {
            if (!linked[node])
                continue;

            var root = Find(node);
            if (!groups.TryGetValue(root, out var group))
                groups[root] = group = ([], []);
            if (node < outs.Length)
                group.Outs.Add(outs[node]);
            else
                group.Ins.Add(ins[node - outs.Length]);
        }

        return groups.Values;
    }

    private static IReadOnlyList<CashTransferCurrencyPositionDto> BuildPositions(IReadOnlyList<CashTransferTraceItemDto> items)
        => items
            .GroupBy(static item => (item.FundId, item.Currency))
            .OrderBy(static group => group.Key.FundId)
            .ThenBy(static group => group.Key.Currency, StringComparer.Ordinal)
            .Select(static group =>
            {
                var inTransit = group.Where(static item => item.Status == CashTransferTraceStatus.InTransit).ToArray();
                var ahead = group.Where(static item => item.Status == CashTransferTraceStatus.ReceivedAhead).ToArray();
                var oneSided = group
                    .Where(static item => item.Status is CashTransferTraceStatus.AwaitingEvidence or CashTransferTraceStatus.NoCounterpartObserved)
                    .ToArray();
                var unpairedOut = oneSided.Where(static item => item.Outflow is not null).ToArray();
                var unpairedIn = oneSided.Where(static item => item.Inflow is not null).ToArray();
                return new CashTransferCurrencyPositionDto(
                    group.Key.FundId,
                    group.Key.Currency,
                    InTransit: inTransit.Length == 0 ? null : inTransit.Sum(static item => item.Amount),
                    InTransitCount: inTransit.Length,
                    ReceivedAhead: ahead.Length == 0 ? null : ahead.Sum(static item => item.Amount),
                    ReceivedAheadCount: ahead.Length,
                    UnpairedOutflows: unpairedOut.Length == 0 ? null : unpairedOut.Sum(static item => item.Amount),
                    UnpairedOutflowCount: unpairedOut.Length,
                    UnpairedInflows: unpairedIn.Length == 0 ? null : unpairedIn.Sum(static item => item.Amount),
                    UnpairedInflowCount: unpairedIn.Length,
                    AwaitingEvidenceCount: oneSided.Count(static item => item.Status == CashTransferTraceStatus.AwaitingEvidence),
                    AmbiguousCount: group.Count(static item => item.Status == CashTransferTraceStatus.Ambiguous),
                    CompletedCount: group.Count(static item => item.Status == CashTransferTraceStatus.Completed));
            })
            .ToArray();

    private static CashTransferTraceItemDto OneSided(
        Leg leg,
        IReadOnlyDictionary<Guid, CashTransferTraceAccount> accounts,
        CashTransferTraceStatus status,
        int? candidates,
        string note)
    {
        var dto = ToLeg(leg, accounts);
        var isOutflow = leg.Movement.Amount < 0m;
        return new CashTransferTraceItemDto(
            TransferKey: LegKey(leg),
            Status: status,
            FundId: accounts[leg.Movement.FundAccountId].FundId,
            Currency: leg.Movement.Currency!,
            Amount: Math.Abs(leg.Movement.Amount),
            Outflow: isOutflow ? dto : null,
            Inflow: isOutflow ? null : dto,
            DaysBetweenLegs: null,
            ReferenceAgrees: null,
            CandidateCount: candidates,
            Note: note);
    }

    private static CashTransferLegDto ToLeg(Leg leg, IReadOnlyDictionary<Guid, CashTransferTraceAccount> accounts)
    {
        var movement = leg.Movement;
        var account = accounts[movement.FundAccountId];
        return new CashTransferLegDto(
            movement.FundAccountId,
            account.DisplayName,
            account.AccountType,
            account.Institution,
            movement.BookingDate,
            movement.ValueDate,
            movement.Amount,
            SourceLabel(movement.Source),
            movement.DeclaredTransfer,
            movement.TypeLabel,
            movement.Reference ?? movement.ExternalId,
            movement.Description,
            movement.Source switch
            {
                CashMovementSource.BankStatementLines => movement.BankEvidence ?? $"Bank statement batch {movement.SourceGroup}",
                CashMovementSource.BrokerageSync => "Brokerage sync activity history",
                _ => movement.SourceGroup
            });
    }

    private static bool? ReferenceAgrees(CashMovementObservation left, CashMovementObservation right)
        => string.IsNullOrWhiteSpace(left.Reference) || string.IsNullOrWhiteSpace(right.Reference)
            ? null
            : string.Equals(left.Reference.Trim(), right.Reference.Trim(), StringComparison.OrdinalIgnoreCase);

    private static string LegKey(Leg leg)
        => string.Create(
            CultureInfo.InvariantCulture,
            $"{leg.Movement.FundAccountId:N}:{leg.Movement.BookingDate:yyyyMMdd}:{leg.Movement.Amount:0.############################}:{leg.Movement.Currency}:{leg.Occurrence}");

    private static string SourceLabel(CashMovementSource source)
        => source switch
        {
            CashMovementSource.BankStatementLines => "Bank statement lines",
            CashMovementSource.BrokerageSync => "Brokerage sync",
            _ => "Statement import evidence"
        };

    private static int StatusOrder(CashTransferTraceStatus status) => status switch
    {
        CashTransferTraceStatus.InTransit => 0,
        CashTransferTraceStatus.ReceivedAhead => 1,
        CashTransferTraceStatus.Ambiguous => 2,
        CashTransferTraceStatus.AwaitingEvidence => 3,
        CashTransferTraceStatus.NoCounterpartObserved => 4,
        _ => 5
    };

    private static string Iso(DateOnly date) => date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

    private static string Plural(int count, string noun)
        => string.Create(CultureInfo.InvariantCulture, $"{count} {noun}{(count == 1 ? string.Empty : "s")}");

    private sealed record Leg(int Index, CashMovementObservation Movement)
    {
        public int Occurrence { get; set; }
    }
}
