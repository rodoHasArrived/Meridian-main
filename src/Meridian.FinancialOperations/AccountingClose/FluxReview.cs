namespace Meridian.FinancialOperations.AccountingClose;

/// <summary>How a flux rule combines its absolute and percentage limits.</summary>
public enum FluxThresholdMode
{
    /// <summary>The movement needs an explanation when it passes either limit.</summary>
    Either,

    /// <summary>The movement needs an explanation only when it passes both limits.</summary>
    Both
}

/// <summary>Where a flux line stands in review.</summary>
public enum FluxLineStatus
{
    /// <summary>The movement is inside the limits.</summary>
    WithinThreshold,

    /// <summary>The movement passes a limit and has no valid explanation.</summary>
    ExplanationRequired,

    /// <summary>An explanation exists, but for a different pair of snapshots.</summary>
    ExplanationStale,

    /// <summary>The movement passes a limit and a valid explanation is recorded.</summary>
    Explained
}

/// <summary>
/// Limits for accounts whose code starts with <paramref name="AccountCodePrefix"/>. The longest
/// matching prefix wins; an empty prefix is the default rule. Limits apply to absolute movement.
/// </summary>
public sealed record FluxThresholdRule(
    string AccountCodePrefix,
    decimal AbsoluteThreshold,
    decimal PercentThreshold,
    FluxThresholdMode Mode = FluxThresholdMode.Either);

/// <summary>A versioned set of flux limits.</summary>
public sealed record FluxThresholdPolicy(string PolicyId, int Version, IReadOnlyList<FluxThresholdRule> Rules);

/// <summary>One account balance in a retained snapshot.</summary>
public sealed record FluxAccountBalance(string AccountCode, string AccountName, string Currency, decimal Balance);

/// <summary>
/// A retained ledger snapshot. Flux always compares two retained snapshots and never recomputes
/// a prior period from current state. Simulated or fixture snapshots can be reviewed but never
/// clear close.
/// </summary>
public sealed record FluxSnapshot(
    string SnapshotId,
    DateOnly AsOf,
    IReadOnlyList<FluxAccountBalance> Balances,
    bool IsSimulated = false);

/// <summary>
/// An operator's explanation of one account movement. It is valid only for the exact pair of
/// snapshots it names, so a change to either balance, or a comparison with a different prior
/// period, requires a fresh explanation.
/// </summary>
public sealed record FluxExplanation(
    string AccountCode,
    string Currency,
    string CurrentSnapshotId,
    string PriorSnapshotId,
    string Text,
    string ExplainedBy,
    DateTimeOffset ExplainedAtUtc,
    IReadOnlyList<string> EvidenceReferences);

/// <summary>One account's movement between the two snapshots.</summary>
public sealed record FluxLine(
    string AccountCode,
    string AccountName,
    string Currency,
    decimal PriorBalance,
    decimal CurrentBalance,
    decimal Change,
    decimal? PercentChange,
    FluxThresholdRule AppliedRule,
    bool ThresholdBreached,
    FluxLineStatus Status,
    string Detail,
    FluxExplanation? Explanation);

/// <summary>Result of <see cref="FluxReviewCalculator.Review"/>.</summary>
public sealed record FluxReviewResult(
    string CurrentSnapshotId,
    string PriorSnapshotId,
    string PolicyId,
    int PolicyVersion,
    IReadOnlyList<FluxLine> Lines,
    IReadOnlyList<string> CloseBlockers)
{
    /// <summary>True when no blocker stops close.</summary>
    public bool ClearsClose => CloseBlockers.Count == 0;
}

/// <summary>
/// Period-over-period flux review for close. Compares two retained snapshots account by account
/// and currency by currency (amounts in different currencies are never netted), applies the
/// policy's limits, and attaches operator explanations. Every movement past a limit must carry an
/// explanation for exactly the current snapshot before close can proceed.
/// </summary>
public static class FluxReviewCalculator
{
    /// <summary>Shortest explanation text accepted, so a placeholder cannot clear a blocker.</summary>
    public const int MinimumExplanationLength = 15;

    public static FluxReviewResult Review(
        FluxSnapshot current,
        FluxSnapshot prior,
        FluxThresholdPolicy policy,
        IReadOnlyList<FluxExplanation>? explanations = null)
    {
        ArgumentNullException.ThrowIfNull(current);
        ArgumentNullException.ThrowIfNull(prior);
        ArgumentNullException.ThrowIfNull(policy);
        if (prior.AsOf >= current.AsOf)
            throw new ArgumentException("The prior snapshot must be dated before the current snapshot.", nameof(prior));
        if (string.Equals(prior.SnapshotId, current.SnapshotId, StringComparison.Ordinal))
            throw new ArgumentException("Flux review needs two different snapshots.", nameof(prior));
        var defaultRule = policy.Rules.FirstOrDefault(rule => rule.AccountCodePrefix.Length == 0)
            ?? throw new ArgumentException("The policy must declare a default rule with an empty account prefix.", nameof(policy));
        foreach (var rule in policy.Rules)
        {
            if (rule.AbsoluteThreshold < 0m || rule.PercentThreshold < 0m)
                throw new ArgumentException($"Rule '{rule.AccountCodePrefix}' has a negative limit.", nameof(policy));
        }

        var currentBalances = Index(current, nameof(current));
        var priorBalances = Index(prior, nameof(prior));
        // Prefer the latest explanation for this exact snapshot pair; one written for other
        // snapshots only shows as stale when no explanation for this pair exists.
        bool ForThisPair(FluxExplanation explanation) =>
            string.Equals(explanation.CurrentSnapshotId, current.SnapshotId, StringComparison.Ordinal) &&
            string.Equals(explanation.PriorSnapshotId, prior.SnapshotId, StringComparison.Ordinal);
        var explanationIndex = (explanations ?? [])
            .GroupBy(explanation => Key(explanation.AccountCode, explanation.Currency))
            .ToDictionary(group => group.Key, group => group
                .OrderByDescending(ForThisPair).ThenByDescending(explanation => explanation.ExplainedAtUtc).First());

        var lines = new List<FluxLine>();
        foreach (var key in currentBalances.Keys.Union(priorBalances.Keys).Order(StringComparer.Ordinal))
        {
            currentBalances.TryGetValue(key, out var now);
            priorBalances.TryGetValue(key, out var before);
            var code = (now ?? before)!.AccountCode;
            var currency = (now ?? before)!.Currency;
            var name = now?.AccountName ?? before!.AccountName;
            var priorBalance = before?.Balance ?? 0m;
            var currentBalance = now?.Balance ?? 0m;
            var change = currentBalance - priorBalance;
            decimal? percent = priorBalance == 0m ? null : Math.Round(change / Math.Abs(priorBalance) * 100m, 4);
            var rule = policy.Rules
                .Where(candidate => code.StartsWith(candidate.AccountCodePrefix, StringComparison.OrdinalIgnoreCase))
                .OrderByDescending(candidate => candidate.AccountCodePrefix.Length)
                .FirstOrDefault() ?? defaultRule;

            var absoluteBreached = Math.Abs(change) > rule.AbsoluteThreshold;
            // With no prior balance a percentage is undefined; any nonzero movement counts as past the percentage limit.
            var percentBreached = percent is null ? change != 0m : Math.Abs(percent.Value) > rule.PercentThreshold;
            var breached = rule.Mode == FluxThresholdMode.Either ? absoluteBreached || percentBreached : absoluteBreached && percentBreached;
            if (change == 0m)
                breached = false;

            explanationIndex.TryGetValue(key, out var explanation);
            FluxLineStatus status;
            string detail;
            if (!breached)
            {
                status = FluxLineStatus.WithinThreshold;
                detail = "Movement is within the policy limits.";
            }
            else if (explanation is null)
            {
                status = FluxLineStatus.ExplanationRequired;
                detail = Describe(before is null, now is null, change, percent, rule) + " An explanation is required.";
            }
            else if (!ForThisPair(explanation))
            {
                status = FluxLineStatus.ExplanationStale;
                detail = $"The explanation was written for snapshots '{explanation.PriorSnapshotId}' to '{explanation.CurrentSnapshotId}', not '{prior.SnapshotId}' to '{current.SnapshotId}'. Review it again.";
            }
            else if (string.IsNullOrWhiteSpace(explanation.ExplainedBy) || explanation.Text.Trim().Length < MinimumExplanationLength)
            {
                status = FluxLineStatus.ExplanationRequired;
                detail = $"The explanation needs a named author and at least {MinimumExplanationLength} characters.";
            }
            else
            {
                status = FluxLineStatus.Explained;
                detail = Describe(before is null, now is null, change, percent, rule) + $" Explained by {explanation.ExplainedBy}.";
            }

            lines.Add(new FluxLine(code, name, currency, priorBalance, currentBalance, change, percent, rule, breached, status, detail,
                explanation));
        }

        var blockers = new List<string>();
        if (current.IsSimulated || prior.IsSimulated)
            blockers.Add("A simulated or fixture snapshot is part of this review; it cannot clear close.");
        foreach (var line in lines.Where(line => line.Status is FluxLineStatus.ExplanationRequired or FluxLineStatus.ExplanationStale))
            blockers.Add($"{line.AccountCode} ({line.Currency}): {line.Detail}");

        return new FluxReviewResult(current.SnapshotId, prior.SnapshotId, policy.PolicyId, policy.Version, lines, blockers);
    }

    private static Dictionary<string, FluxAccountBalance> Index(FluxSnapshot snapshot, string parameter)
    {
        var index = new Dictionary<string, FluxAccountBalance>(StringComparer.Ordinal);
        foreach (var balance in snapshot.Balances)
        {
            if (string.IsNullOrWhiteSpace(balance.AccountCode) || string.IsNullOrWhiteSpace(balance.Currency))
                throw new ArgumentException($"Snapshot '{snapshot.SnapshotId}' has a balance without an account code or currency.", parameter);
            if (!index.TryAdd(Key(balance.AccountCode, balance.Currency), balance))
                throw new ArgumentException($"Snapshot '{snapshot.SnapshotId}' lists account '{balance.AccountCode}' in {balance.Currency} twice.", parameter);
        }

        return index;
    }

    private static string Key(string accountCode, string currency) =>
        $"{accountCode.Trim().ToUpperInvariant()}|{currency.Trim().ToUpperInvariant()}";

    private static string Describe(bool isNew, bool isRemoved, decimal change, decimal? percent, FluxThresholdRule rule)
    {
        var movement = isNew ? $"New balance of {change}"
            : isRemoved ? $"Balance cleared by {change}"
            : percent is null ? $"Moved {change} from a zero balance"
            : $"Moved {change} ({percent}%)";
        return $"{movement}; limits are {rule.AbsoluteThreshold} and {rule.PercentThreshold}% ({rule.Mode}).";
    }
}
