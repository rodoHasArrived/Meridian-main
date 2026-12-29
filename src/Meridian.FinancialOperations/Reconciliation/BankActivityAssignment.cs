using Meridian.Contracts.Integrations;

namespace Meridian.FinancialOperations.Reconciliation;

/// <summary>
/// Booked feed activity corroborates a bank statement. Resolve every competing claim at
/// a given priority together before allowing a weaker rule to use any remaining activity.
/// </summary>
internal sealed class BankActivityAssignment
{
    internal sealed record Decision(string Rule, string Status, int Count, BookedBankActivity[] Rows);

    private sealed record Claim(BankStatementMovement Movement, BookedBankActivity[] Pool,
        BookedBankActivity[] Selected, string? Problem = null);

    private readonly Dictionary<Guid, Decision> _decisions = [];
    private readonly HashSet<Guid> _claimed = [];
    private readonly HashSet<Guid> _contested = [];
    private readonly StatementBankActivity _bank;
    private readonly BankActivityWindow _window;

    /// <param name="calendar">The calendar the ledger matcher measured settlement windows on; null replays
    /// revisions before v7, which counted calendar days.</param>
    public BankActivityAssignment(StatementBankActivity bank, StatementToleranceProfile profile, DateOnly start, DateOnly end,
        IAccountingCalendar? calendar)
    {
        _bank = bank;
        _window = new(profile.TransactionRules.Select(r => Math.Abs(r.SettlementDateTolerance.Days)).DefaultIfEmpty().Max(), calendar);
        // A value date inside the window cannot move a different period's cash
        // into this reconciliation, even when the payment identifier agrees.
        foreach (var row in bank.Movements.Where(m => m.Date < start || m.Date > end))
            _decisions.Add(row.LineId, new("bank-statement-period-v1", "DateConflict", 0, []));
        if (!bank.Current || !bank.FeedConnected)
            return;

        // Provider IDs are opaque. A free-form bank reference is only a secondary signal.
        Identity("bank-transaction-id-v1", m => m.ExternalId, StringComparer.Ordinal);
        Identity("bank-reference-v1", m => m.Reference, StringComparer.OrdinalIgnoreCase);

        ByDate("bank-amount-date-v1", static amount => amount, split: false);
        ByDate("bank-split-v1", static amount => Math.Sign(amount), split: true);
    }

    public Decision For(BankStatementMovement movement)
    {
        if (!_bank.Current)
            return new("bank-authority-v1", "Stale", 0, []);
        if (_decisions.TryGetValue(movement.LineId, out var decision))
            return decision;
        if (!_bank.FeedConnected)
            return new("bank-statement-only-v1", "StatementOnly", 0, []);
        return new("bank-coverage-v1", "Missing", 0, []);
    }

    public IEnumerable<BookedBankActivity> Unallocated() =>
        _bank.Booked.Where(r => !_claimed.Contains(r.LineId)).OrderBy(r => r.LineId);

    public bool Contested(Guid id) => _contested.Contains(id);

    private IEnumerable<BankStatementMovement> Open() => _bank.Movements.Where(m => !_decisions.ContainsKey(m.LineId));

    private IEnumerable<BookedBankActivity> Remaining() => Unallocated().Where(r => !Contested(r.LineId));

    private bool InWindow(BankStatementMovement m, BookedBankActivity r) =>
        _window.Contains(m.Date, r.Date) || _window.Contains(m.ValueDate, r.Date);

    private void Identity(string rule, Func<BankStatementMovement, string?> select, StringComparer comparer)
    {
        var ids = _bank.Booked.ToLookup(r => r.TransactionId.Trim(), comparer);
        foreach (var group in Open().Where(m => !string.IsNullOrWhiteSpace(select(m)))
                     .GroupBy(m => select(m)!.Trim(), comparer))
        {
            var candidates = ids[group.Key].ToArray();
            if (candidates.Length == 0)
                continue;
            if (candidates.Length > 1 || group.Count() > 1 ||
                _claimed.Contains(candidates[0].LineId) || Contested(candidates[0].LineId))
            {
                foreach (var movement in group)
                    _decisions.Add(movement.LineId, new(rule, "Ambiguous", candidates.Length, []));
                foreach (var candidate in candidates)
                    _contested.Add(candidate.LineId);
                continue;
            }
            var single = group.Single();
            var pair = Pair(single, candidates);
            _decisions.Add(single.LineId, new(rule, pair.Problem ?? "Confirmed", 1, candidates));
            _claimed.Add(candidates[0].LineId);
        }
    }

    private void ByDate(string rule, Func<decimal, decimal> bucket, bool split)
    {
        var index = Remaining().GroupBy(r => bucket(r.Amount))
            .ToDictionary(g => g.Key, g => new BankActivityDateIndex(g));
        var proposals = new List<Claim>();
        foreach (var movement in Open())
        {
            if (!index.TryGetValue(bucket(movement.Amount), out var dates))
                continue;
            var pool = dates.Candidates(movement, _window, split ? ReconciliationMatchKernel.MaxSplitSearchCandidates : 1,
                out var count);
            if (count == 0)
                continue;
            if (pool.Length == 0)
                _decisions.Add(movement.LineId, new(rule, "Ambiguous", count, []));
            else if (!split)
                proposals.Add(Pair(movement, pool));
            else if (pool.Length >= 2)
                proposals.Add(Split(movement, pool));
        }
        foreach (var dates in index.Values)
            dates.MarkContested(_contested);
        Resolve(rule, proposals);
    }

    private Claim Pair(BankStatementMovement movement, BookedBankActivity[] pool)
    {
        var booked = pool[0];
        return new(movement, pool, pool, movement.Amount != booked.Amount ? "AmountConflict" :
            !InWindow(movement, booked) ? "DateConflict" : null);
    }

    private static Claim Split(BankStatementMovement movement, BookedBankActivity[] pool)
    {
        var candidates = pool.Select(r => new ReconciliationMatchKernel.SplitCandidate(r.LineId.ToString("D"), r.Amount)).ToArray();
        if (!ReconciliationMatchKernel.TryFindUniqueSplit(movement.Amount, candidates, 0m, 4, null,
                out var legs, out _, out var ambiguous))
            return ambiguous ? new(movement, pool, [], "Ambiguous") : new(movement, [], []);
        var members = legs.Select(leg => Guid.Parse(leg.Id)).ToHashSet();
        return new(movement, pool, pool.Where(r => members.Contains(r.LineId)).OrderBy(r => r.LineId).ToArray());
    }

    private void Resolve(string rule, IEnumerable<Claim> candidates)
    {
        var claims = candidates.Where(c => c.Pool.Length > 0).ToArray();
        var demand = claims.SelectMany(c => c.Selected.Length == 0 ? c.Pool : c.Selected)
            .CountBy(r => r.LineId).ToDictionary();
        foreach (var claim in claims)
        {
            var ambiguous = claim.Selected.Length == 0 || claim.Selected.Any(r => demand[r.LineId] > 1 || Contested(r.LineId));
            if (ambiguous)
            {
                foreach (var row in claim.Selected.Length == 0 ? claim.Pool : claim.Selected)
                    _contested.Add(row.LineId);
            }
            else
            {
                foreach (var row in claim.Selected)
                    if (!_claimed.Add(row.LineId))
                        throw new InvalidDataException("A booked bank movement was allocated twice.");
            }
            _decisions.Add(claim.Movement.LineId, new(rule, ambiguous ? "Ambiguous" : claim.Problem ?? "Confirmed",
                claim.Pool.Length, ambiguous ? [] : claim.Selected));
        }
    }
}
