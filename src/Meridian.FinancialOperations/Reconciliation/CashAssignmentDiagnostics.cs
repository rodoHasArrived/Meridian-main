using Meridian.Contracts.Ledger;
using Meridian.Domain.Reconciliation;
using Meridian.FSharp.Ledger;
using ReconciliationRun = Meridian.Domain.Reconciliation.ReconciliationRun;

namespace Meridian.FinancialOperations.Reconciliation;

/// <summary>Evidence for a diagnostic row. Entry IDs are unique only within their source snapshot.</summary>
public sealed record CashRowEvidence(string SnapshotId, string SnapshotVersion, string EntryId, string SourceReference,
    decimal SourceAmount, string SourceCurrency, decimal AmountBase, DateTimeOffset PostedAtUtc);

/// <summary>
/// Signed difference is left minus right. The rounding bound assumes independent rounding to nearest
/// minor unit on each side. Overlap is not proof of common origin and never increases eligibility.
/// </summary>
public sealed record CashPairEvidence(CashRowEvidence Left, CashRowEvidence Right, string RuleId, decimal Allowed,
    decimal Score, bool ByBusinessDay, decimal? CombinedRoundingBound)
{
    public decimal SignedDifference => Left.AmountBase - Right.AmountBase;
    public decimal? BeyondRoundingBound => CombinedRoundingBound is { } bound
        ? Math.Max(0m, Math.Abs(SignedDifference) - bound) : null;

    public string RoundingAssumption => CombinedRoundingBound is null
        ? "Unavailable for converted, adjusted or off-grid amounts."
        : "Each source rounded independently to the nearest currency minor unit. Overlap alone cannot explain a discrepancy.";
}

/// <summary>These rows collectively have too few eligible counterparties, even after reassignment.</summary>
public sealed record CashMatchingDeficiency(CashRowEvidence[] Rows, CashRowEvidence[] EligibleCounterparties)
{
    public int MinimumUnmatched => Rows.Length - EligibleCounterparties.Length;
}

/// <summary>One-to-one comparison before split and fuzzy stages. Never a posting or an authorized match.</summary>
public sealed record CashAssignmentDiagnostic(string Account, string Currency, CashPairEvidence[] BestFirst,
    CashPairEvidence[] Maximum, CashPairEvidence[]? Alternative, CashMatchingDeficiency[] Deficiencies)
{
    public int AvoidableUnmatchedRows => 2 * (Maximum.Length - BestFirst.Length);
    public decimal AbsoluteDiscrepancy => Maximum.Sum(pair => Math.Abs(pair.SignedDifference));
    public decimal SignedDiscrepancy => Maximum.Sum(pair => pair.SignedDifference);
}

public sealed record CashAssignmentReport(Guid RunId, string ProfileId, int ProfileVersion, decimal? AbsorbedVarianceCap,
    CashAssignmentDiagnostic[] Buckets);

/// <summary>Before and after are diagnostic assignments, including any changes to other pairs.</summary>
public sealed record CashCorrectionImpact(Guid RunId, string ProfileId, int ProfileVersion, CashRowEvidence Original, decimal ProposedBaseAmount,
    CashAssignmentDiagnostic Before, CashAssignmentDiagnostic After)
{
    public int ChangeInMatchedPairs => After.Maximum.Length - Before.Maximum.Length;
    public decimal ChangeInAbsoluteDiscrepancy => After.AbsoluteDiscrepancy - Before.AbsoluteDiscrepancy;
}

public sealed partial class ReconciliationMatchingEngine
{
    /// <summary>What if one normalized amount changed? Re-evaluate that bucket without altering source evidence.</summary>
    public CashCorrectionImpact PreviewCashCorrection(ReconciliationRun run, StatementToleranceProfile profile,
        string snapshotId, string entryId, decimal proposedBaseAmount)
    {
        ArgumentNullException.ThrowIfNull(run);
        ArgumentNullException.ThrowIfNull(profile);
        ValidateSnapshots(run);
        if (run.SourceSnapshots.Count(s => s.SnapshotId == snapshotId) != 1)
            throw new ArgumentException("Identify one snapshot in a two-snapshot comparison.", nameof(snapshotId));

        var bucket = CashBuckets(run).SingleOrDefault(rows => rows.Any(r => r.SnapshotId == snapshotId && r.Entry.CashEntryId == entryId))
            ?? throw new ArgumentException("The source entry was not found.", nameof(entryId));
        var original = bucket.Single(r => r.SnapshotId == snapshotId && r.Entry.CashEntryId == entryId);
        var revised = bucket.Select(r => r.Key == original.Key ? r with { Entry = r.Entry with { AmountBase = proposedBaseAmount } } : r)
            .OrderBy(r => r.Entry.AmountBase).ThenBy(r => r.Entry.CashEntryId, StringComparer.Ordinal).ThenBy(r => r.SourceOrder).ToArray();
        return new(run.RunId, profile.ProfileId, profile.Version, new(snapshotId, run.SourceSnapshots[original.SourceOrder].Version, entryId, original.Entry.SourceReference,
            original.Entry.Amount, original.Entry.Currency, original.Entry.AmountBase, original.Entry.PostedAtUtc), proposedBaseAmount,
            DiagnoseBucket(bucket, run, profile), DiagnoseBucket(revised, run, profile));
    }

    /// <summary>
    /// Read-only comparison of two snapshots, by account and base currency. Finds a maximum number of
    /// eligible pairs and one alternative when possible. Does not minimize cost or change Run results.
    /// Limits reviewed populations to 512 rows per bucket before quadratic candidate enumeration.
    /// </summary>
    public CashAssignmentReport DiagnoseCash(ReconciliationRun run, StatementToleranceProfile profile)
    {
        ArgumentNullException.ThrowIfNull(run);
        ArgumentNullException.ThrowIfNull(profile);
        ValidateSnapshots(run);
        var buckets = CashBuckets(run).Select(entries => DiagnoseBucket(entries, run, profile)).ToArray();
        return new(run.RunId, profile.ProfileId, profile.Version, profile.AbsorbedVarianceCap, buckets);
    }

    private static void ValidateSnapshots(ReconciliationRun run)
    {
        if (run.SourceSnapshots.Count != 2 || run.SourceSnapshots.Select(s => s.SnapshotId).Distinct().Count() != 2)
            throw new ArgumentException("Select two distinct snapshots for one-to-one cash diagnostics.", nameof(run));
        foreach (var snapshot in run.SourceSnapshots)
        {
            if (string.IsNullOrWhiteSpace(snapshot.SnapshotId) || snapshot.SnapshotId.Contains('\u001f') ||
                snapshot.CashEntries.Any(e => string.IsNullOrWhiteSpace(e.CashEntryId) || string.IsNullOrWhiteSpace(e.BaseCurrency)
                    || string.IsNullOrWhiteSpace(e.AccountId)) ||
                snapshot.CashEntries.Select(e => e.CashEntryId).Distinct().Count() != snapshot.CashEntries.Count)
                throw new ArgumentException("Cash diagnostics require identifiable accounts, currencies and unique snapshot-local rows.", nameof(run));
        }
    }

    private CashAssignmentDiagnostic DiagnoseBucket(SidedCash[] entries, ReconciliationRun run, StatementToleranceProfile profile)
    {
        if (entries.Length > 512)
            throw new ArgumentException("Cash diagnostics support at most 512 rows per account and currency.", nameof(run));

        var currency = NormalizeCurrency(entries[0].Entry.BaseCurrency);
        var minor = 1m;
        for (var i = 0; i < CurrencyMinorUnits.GetPrecision(currency); i++)
            minor /= 10m;

        var lines = Lines(entries);
        var evidence = entries.Select(c => new CashRowEvidence(c.SnapshotId, run.SourceSnapshots[c.SourceOrder].Version,
            c.Entry.CashEntryId, c.Entry.SourceReference, c.Entry.Amount, c.Entry.Currency, c.Entry.AmountBase, c.Entry.PostedAtUtc)).ToArray();
        bool Comparable(CashRowEvidence row) =>
            NormalizeCurrency(row.SourceCurrency) == currency && row.SourceAmount == row.AmountBase && row.AmountBase % minor == 0;
        var ranked = new List<(int Left, int Right)>();
        var eligible = new Dictionary<(int, int), CashPairEvidence>();
        void Add(int left, int right, string rule, decimal allowed, decimal score, bool businessDay)
        {
            if (eligible.TryAdd((left, right), new(evidence[left], evidence[right], rule, allowed, score, businessDay,
                Comparable(evidence[left]) && Comparable(evidence[right]) ? minor : null)))
                ranked.Add((left, right));
        }

        // Seed the same exact winners, retaining all other same-period equalities
        // for alternating paths even when the profile has no tolerance rules.
        foreach (var (left, right) in SnapshotMatching.ExactCash(lines).Pairs)
            Add(left, right, ExactCashRuleId, 0m, 0m, false);
        foreach (var group in lines.Select((line, i) => (line, i)).GroupBy(x => (x.line.Period, x.line.Amount)))
        {
            foreach (var left in group.Where(x => x.line.SourceOrder == 0))
                foreach (var right in group.Where(x => x.line.SourceOrder == 1))
                    Add(left.i, right.i, ExactCashRuleId, 0m, 0m, false);
        }

        var limits = profile.CashRules.Select(rule => rule.Limits).ToArray();
        foreach (var pair in SnapshotMatching.CashCandidates(lines, limits, _calendar.CountBusinessDaysBetween))
            Add(pair.Left, pair.Right, profile.CashRules[pair.Rule].RuleId, pair.Allowed, pair.Score, pair.ByBusinessDay);

        var result = new CashAssignmentSearch(entries.Select(e => e.SourceOrder).ToArray(), ranked).Solve();
        CashPairEvidence[] Pairs(int[] partner) =>
            [.. ranked.Where(edge => partner[edge.Left] == edge.Right).Select(edge => eligible[edge])];
        var deficiencies = result.Deficiencies.Select(w => new CashMatchingDeficiency(
            [.. w.Members.Select(i => evidence[i])], [.. w.Neighbors.Select(i => evidence[i])])).ToArray();
        return new(entries[0].Entry.AccountId.Trim().ToUpperInvariant(), currency, Pairs(result.Greedy), Pairs(result.Maximum),
            result.Alternative is null ? null : Pairs(result.Alternative), deficiencies);
    }
}
