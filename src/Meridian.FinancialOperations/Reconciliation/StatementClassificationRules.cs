using System.Text.Json.Serialization;

namespace Meridian.FinancialOperations.Reconciliation;

/// <summary>Lifecycle of a classification rule. Only <see cref="Promoted"/> rules act.</summary>
public enum StatementClassificationRuleStatus
{
    Candidate,
    Promoted,
    Retired
}

/// <summary>Cash direction a rule applies to.</summary>
public enum StatementMovementDirection
{
    Inflow,
    Outflow
}

/// <summary>How a movement was classified.</summary>
public enum StatementClassificationOutcome
{
    /// <summary>No promoted rule matched; the row stays with an operator.</summary>
    Unmatched,

    /// <summary>Exactly one promoted rule matched and a draft journal was proposed.</summary>
    Proposed,

    /// <summary>Promoted rules with different targets matched; nothing is proposed.</summary>
    Conflict,

    /// <summary>The rule book is switched off; nothing acts.</summary>
    Disabled
}

/// <summary>
/// A verified statement movement in the shape classification rules read. <see cref="Amount"/> is
/// signed: positive is an inflow to <see cref="CashAccountCode"/>, negative an outflow.
/// </summary>
public sealed record StatementMovementForClassification(
    string LineId,
    DateOnly Date,
    decimal Amount,
    string Currency,
    string TransactionType,
    string? Counterparty,
    string Description,
    string CashAccountCode);

/// <summary>
/// An operator-written rule from statement movements to a GL account. It must combine a
/// transaction type with a counterparty or a description, never one signal alone, and it is
/// bound to one currency and one direction so it cannot act across those boundaries.
/// Descriptions match exactly or by a declared prefix, never by substring.
/// </summary>
public sealed record StatementClassificationRule(
    string RuleId,
    int Version,
    StatementClassificationRuleStatus Status,
    string TransactionType,
    string Currency,
    StatementMovementDirection Direction,
    string TargetAccountCode,
    string? Counterparty = null,
    string? DescriptionExact = null,
    string? DescriptionPrefix = null,
    decimal? MinimumAbsoluteAmount = null,
    decimal? MaximumAbsoluteAmount = null,
    string? CashAccountCode = null,
    decimal? ApprovalThreshold = null,
    IReadOnlyDictionary<string, string>? Dimensions = null,
    StatementRulePromotionRecord? Promotion = null)
{
    /// <summary>Who promoted the rule, from its promotion record.</summary>
    public string? PromotedBy => Promotion?.PromotedBy;

    /// <summary>Reasons the rule definition is unsafe; an empty list means it can be used.</summary>
    public IReadOnlyList<string> Validate()
    {
        var problems = new List<string>();
        if (string.IsNullOrWhiteSpace(RuleId))
            problems.Add("The rule needs an id.");
        if (Version < 1)
            problems.Add("The rule version starts at 1.");
        if (string.IsNullOrWhiteSpace(TransactionType))
            problems.Add("The rule needs a statement transaction type.");
        if (string.IsNullOrWhiteSpace(Currency))
            problems.Add("The rule needs a currency.");
        if (string.IsNullOrWhiteSpace(TargetAccountCode))
            problems.Add("The rule needs a target account.");
        if (string.IsNullOrWhiteSpace(Counterparty) && string.IsNullOrWhiteSpace(DescriptionExact) && string.IsNullOrWhiteSpace(DescriptionPrefix))
            problems.Add("The rule must name a counterparty or a description; a transaction type alone is not enough.");
        if (!string.IsNullOrWhiteSpace(DescriptionExact) && !string.IsNullOrWhiteSpace(DescriptionPrefix))
            problems.Add("Use either an exact description or a prefix, not both.");
        if (!string.IsNullOrWhiteSpace(DescriptionPrefix) && DescriptionPrefix.Trim().Length < 4)
            problems.Add("A description prefix needs at least 4 characters.");
        if (MinimumAbsoluteAmount is < 0m || MaximumAbsoluteAmount is < 0m)
            problems.Add("Amount bounds cannot be negative.");
        if (MinimumAbsoluteAmount is { } min && MaximumAbsoluteAmount is { } max && min > max)
            problems.Add("The minimum amount is above the maximum.");
        if (ApprovalThreshold is < 0m)
            problems.Add("The approval threshold cannot be negative.");
        if (Status == StatementClassificationRuleStatus.Promoted)
            problems.AddRange(ValidatePromotion());
        return problems;
    }

    private IEnumerable<string> ValidatePromotion()
    {
        if (Promotion is not { } promotion)
        {
            yield return "A promoted rule needs the promotion record the gate produced.";
            yield break;
        }

        if (string.IsNullOrWhiteSpace(promotion.PromotedBy))
            yield return "A promoted rule must name who promoted it.";
        var replay = promotion.Replay;
        if (!string.Equals(replay.RuleId, RuleId, StringComparison.Ordinal) || replay.RuleVersion != Version)
            yield return "The promotion evidence was recorded for a different rule or version.";
        if (promotion.MinimumMatches < StatementRulePromotionGate.MinimumMatchesFloor ||
            promotion.MinimumPrecisionLowerBound < StatementRulePromotionGate.MinimumPrecisionLowerBoundFloor)
            yield return "The promotion was judged against limits below the gate's floor.";
        if (replay.Matches < promotion.MinimumMatches || replay.PrecisionLowerBound < promotion.MinimumPrecisionLowerBound)
            yield return "The promotion evidence does not meet the limits it was judged against.";
    }

    /// <summary>True when every predicate of the rule holds for the movement. Status is not checked here.</summary>
    public bool Matches(StatementMovementForClassification movement)
    {
        ArgumentNullException.ThrowIfNull(movement);
        if (movement.Amount == 0m)
            return false;
        var direction = movement.Amount > 0m ? StatementMovementDirection.Inflow : StatementMovementDirection.Outflow;
        var absolute = Math.Abs(movement.Amount);
        return direction == Direction
            && Same(movement.Currency, Currency)
            && Same(movement.TransactionType, TransactionType)
            && (string.IsNullOrWhiteSpace(Counterparty) || Same(movement.Counterparty, Counterparty))
            && (string.IsNullOrWhiteSpace(DescriptionExact) || Same(movement.Description, DescriptionExact))
            && (string.IsNullOrWhiteSpace(DescriptionPrefix) || Normalize(movement.Description).StartsWith(Normalize(DescriptionPrefix), StringComparison.Ordinal))
            && (string.IsNullOrWhiteSpace(CashAccountCode) || Same(movement.CashAccountCode, CashAccountCode))
            && (MinimumAbsoluteAmount is null || absolute >= MinimumAbsoluteAmount)
            && (MaximumAbsoluteAmount is null || absolute <= MaximumAbsoluteAmount);
    }

    private static bool Same(string? left, string? right) =>
        left is not null && right is not null && string.Equals(Normalize(left), Normalize(right), StringComparison.Ordinal);

    internal static string Normalize(string value) =>
        string.Join(' ', value.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)).ToUpperInvariant();
}

/// <summary>One line of a proposed journal.</summary>
public sealed record ClassifiedJournalLine(string AccountCode, decimal Debit, decimal Credit, IReadOnlyDictionary<string, string> Dimensions);

/// <summary>
/// A draft journal proposed by a promoted rule. It is a draft for the manual journal workbench,
/// never a posting; <see cref="RequiresApproval"/> marks amounts above the rule's threshold.
/// </summary>
public sealed record ClassifiedJournalProposal(
    string IdempotencyKey,
    string StatementLineId,
    DateOnly AccountingDate,
    string Currency,
    string Description,
    IReadOnlyList<ClassifiedJournalLine> Lines,
    string RuleId,
    int RuleVersion,
    string PromotedBy,
    bool RequiresApproval);

/// <summary>Result of classifying one movement.</summary>
public sealed record StatementClassificationDecision(
    string StatementLineId,
    StatementClassificationOutcome Outcome,
    ClassifiedJournalProposal? Proposal,
    IReadOnlyList<string> MatchedRuleIds,
    IReadOnlyList<string> CandidateRuleIds,
    string Reason);

/// <summary>
/// A versioned set of classification rules with a kill switch. Candidate rules are reported as
/// suggestions but never act; a match by more than one promoted rule with different targets is a
/// conflict and proposes nothing.
/// </summary>
public sealed class StatementClassificationRuleBook
{
    private readonly IReadOnlyList<StatementClassificationRule> _rules;

    public StatementClassificationRuleBook(IEnumerable<StatementClassificationRule> rules, bool enabled = true)
    {
        ArgumentNullException.ThrowIfNull(rules);
        var list = rules.ToArray();
        foreach (var rule in list)
        {
            var problems = rule.Validate();
            if (problems.Count > 0)
                throw new ArgumentException($"Rule '{rule.RuleId}' v{rule.Version} is invalid: {string.Join(" ", problems)}", nameof(rules));
        }

        var duplicate = list.GroupBy(rule => (rule.RuleId, rule.Version)).FirstOrDefault(group => group.Count() > 1);
        if (duplicate is not null)
            throw new ArgumentException($"Rule '{duplicate.Key.RuleId}' v{duplicate.Key.Version} is listed twice.", nameof(rules));
        var doublePromoted = list.Where(rule => rule.Status == StatementClassificationRuleStatus.Promoted)
            .GroupBy(rule => rule.RuleId, StringComparer.Ordinal).FirstOrDefault(group => group.Count() > 1);
        if (doublePromoted is not null)
            throw new ArgumentException($"Rule '{doublePromoted.Key}' has more than one promoted version.", nameof(rules));

        _rules = list;
        Enabled = enabled;
    }

    /// <summary>Kill switch: when false, no rule proposes anything.</summary>
    public bool Enabled { get; }

    public IReadOnlyList<StatementClassificationRule> Rules => _rules;

    public StatementClassificationDecision Classify(StatementMovementForClassification movement)
    {
        ArgumentNullException.ThrowIfNull(movement);
        var candidates = _rules.Where(rule => rule.Status == StatementClassificationRuleStatus.Candidate && rule.Matches(movement))
            .Select(rule => $"{rule.RuleId}@v{rule.Version}").ToArray();
        if (!Enabled)
            return new(movement.LineId, StatementClassificationOutcome.Disabled, null, [], candidates, "Classification rules are switched off.");

        var matched = _rules.Where(rule => rule.Status == StatementClassificationRuleStatus.Promoted && rule.Matches(movement)).ToArray();
        var matchedIds = matched.Select(rule => $"{rule.RuleId}@v{rule.Version}").ToArray();
        if (matched.Length == 0)
            return new(movement.LineId, StatementClassificationOutcome.Unmatched, null, [], candidates, "No promoted rule matches this movement.");
        if (matched.Select(rule => rule.TargetAccountCode.Trim().ToUpperInvariant()).Distinct().Count() > 1)
            return new(movement.LineId, StatementClassificationOutcome.Conflict, null, matchedIds, candidates,
                "Promoted rules with different target accounts match this movement; an operator must classify it.");
        if (matched.Select(rule => DimensionKey(rule.Dimensions)).Distinct(StringComparer.Ordinal).Count() > 1)
            return new(movement.LineId, StatementClassificationOutcome.Conflict, null, matchedIds, candidates,
                "Promoted rules with the same target but different dimensions match this movement; an operator must classify it.");

        // When several rules agree, the strictest approval limit governs: no threshold first, then the lowest.
        var rule = matched.OrderBy(rule => rule.ApprovalThreshold.HasValue).ThenBy(rule => rule.ApprovalThreshold)
            .ThenBy(rule => rule.RuleId, StringComparer.Ordinal).First();
        return new(movement.LineId, StatementClassificationOutcome.Proposed, Propose(movement, rule), matchedIds, candidates,
            $"Rule {rule.RuleId} v{rule.Version}, promoted by {rule.PromotedBy}, classifies this movement to {rule.TargetAccountCode}.");
    }

    private static string DimensionKey(IReadOnlyDictionary<string, string>? dimensions) =>
        dimensions is null ? string.Empty : string.Join('\n', dimensions
            .Select(pair => $"{StatementClassificationRule.Normalize(pair.Key)}={pair.Value.Trim()}")
            .Order(StringComparer.Ordinal));

    private static ClassifiedJournalProposal Propose(StatementMovementForClassification movement, StatementClassificationRule rule)
    {
        var amount = Math.Abs(movement.Amount);
        var dimensions = rule.Dimensions ?? new Dictionary<string, string>();
        var empty = new Dictionary<string, string>();
        ClassifiedJournalLine[] lines = movement.Amount > 0m
            ? [new(movement.CashAccountCode, amount, 0m, empty), new(rule.TargetAccountCode, 0m, amount, dimensions)]
            : [new(rule.TargetAccountCode, amount, 0m, dimensions), new(movement.CashAccountCode, 0m, amount, empty)];
        return new ClassifiedJournalProposal(
            $"statement-classification:{movement.LineId}",
            movement.LineId,
            movement.Date,
            movement.Currency.Trim().ToUpperInvariant(),
            movement.Description,
            lines,
            rule.RuleId,
            rule.Version,
            rule.PromotedBy!,
            rule.ApprovalThreshold is not { } threshold || amount > threshold);
    }
}

/// <summary>A past movement with the account an operator actually chose for it.</summary>
public sealed record AdjudicatedStatementMovement(StatementMovementForClassification Movement, string AdjudicatedAccountCode);

/// <summary>Replay of one rule over adjudicated history.</summary>
public sealed record StatementRuleReplay(
    string RuleId,
    int RuleVersion,
    int Matches,
    int Correct,
    decimal Precision,
    decimal PrecisionLowerBound,
    IReadOnlyList<string> IncorrectLineIds);

/// <summary>
/// Evidence that a rule passed the promotion gate: who promoted it, when, the replay, and the
/// limits it was judged against. The rule book refuses a promoted rule without it.
/// </summary>
public sealed record StatementRulePromotionRecord(
    string PromotedBy,
    DateTimeOffset PromotedAtUtc,
    StatementRuleReplay Replay,
    int MinimumMatches,
    decimal MinimumPrecisionLowerBound)
{
    /// <summary>The rule's author approved it in a book set to single-person operation.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool SelfAttested { get; init; }
}

/// <summary>Promotion decision for a candidate rule.</summary>
public sealed record StatementRulePromotionDecision(bool CanPromote, StatementRuleReplay Replay, IReadOnlyList<string> Reasons);

/// <summary>
/// Gate a candidate must pass before an operator can promote it. The rule is replayed over
/// adjudicated history; promotion needs a minimum number of matches and a lower confidence bound
/// on precision (Wilson score, 95%) at or above the required level. A raw hit count never suffices.
/// </summary>
public static class StatementRulePromotionGate
{
    private const double Z = 1.959964;

    /// <summary>The fewest adjudicated matches any promotion may be judged against.</summary>
    public const int MinimumMatchesFloor = 20;

    /// <summary>The lowest precision lower bound any promotion may be judged against.</summary>
    public const decimal MinimumPrecisionLowerBoundFloor = 0.95m;

    /// <summary>
    /// Promotes a candidate that passes <see cref="Evaluate"/>, attaching the replay as evidence.
    /// Throws with every reason when it does not pass.
    /// </summary>
    public static StatementClassificationRule Promote(
        StatementClassificationRule candidate,
        IEnumerable<AdjudicatedStatementMovement> history,
        string promotedBy,
        DateTimeOffset promotedAtUtc,
        int minimumMatches = MinimumMatchesFloor,
        decimal minimumPrecisionLowerBound = MinimumPrecisionLowerBoundFloor)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(promotedBy);
        var decision = Evaluate(candidate, history, minimumMatches, minimumPrecisionLowerBound);
        if (!decision.CanPromote)
            throw new InvalidOperationException($"Rule '{candidate.RuleId}' v{candidate.Version} cannot be promoted: {string.Join(" ", decision.Reasons)}");
        return candidate with
        {
            Status = StatementClassificationRuleStatus.Promoted,
            Promotion = new StatementRulePromotionRecord(promotedBy.Trim(), promotedAtUtc, decision.Replay, minimumMatches, minimumPrecisionLowerBound)
        };
    }

    public static StatementRuleReplay Replay(StatementClassificationRule rule, IEnumerable<AdjudicatedStatementMovement> history)
    {
        ArgumentNullException.ThrowIfNull(rule);
        ArgumentNullException.ThrowIfNull(history);
        var matches = 0;
        var correct = 0;
        var incorrect = new List<string>();
        foreach (var item in history.Where(item => rule.Matches(item.Movement)))
        {
            matches++;
            if (string.Equals(StatementClassificationRule.Normalize(item.AdjudicatedAccountCode), StatementClassificationRule.Normalize(rule.TargetAccountCode), StringComparison.Ordinal))
                correct++;
            else
                incorrect.Add(item.Movement.LineId);
        }

        var precision = matches == 0 ? 0m : Math.Round((decimal)correct / matches, 6);
        return new StatementRuleReplay(rule.RuleId, rule.Version, matches, correct, precision, WilsonLowerBound(correct, matches), incorrect);
    }

    public static StatementRulePromotionDecision Evaluate(
        StatementClassificationRule rule,
        IEnumerable<AdjudicatedStatementMovement> history,
        int minimumMatches = MinimumMatchesFloor,
        decimal minimumPrecisionLowerBound = MinimumPrecisionLowerBoundFloor)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(minimumMatches, MinimumMatchesFloor);
        ArgumentOutOfRangeException.ThrowIfLessThan(minimumPrecisionLowerBound, MinimumPrecisionLowerBoundFloor);
        var replay = Replay(rule, history);
        var reasons = new List<string>();
        if (rule.Status != StatementClassificationRuleStatus.Candidate)
            reasons.Add("Only a candidate rule can be promoted.");
        reasons.AddRange(rule.Validate());
        if (replay.Matches < minimumMatches)
            reasons.Add($"The rule matched {replay.Matches} adjudicated movement(s); at least {minimumMatches} are required.");
        if (replay.PrecisionLowerBound < minimumPrecisionLowerBound)
            reasons.Add($"The lower precision bound is {replay.PrecisionLowerBound}; at least {minimumPrecisionLowerBound} is required.");
        return new StatementRulePromotionDecision(reasons.Count == 0, replay, reasons);
    }

    /// <summary>Lower bound of the 95% Wilson score interval for <paramref name="successes"/> of <paramref name="trials"/>.</summary>
    public static decimal WilsonLowerBound(int successes, int trials)
    {
        if (trials <= 0)
            return 0m;
        double n = trials;
        var p = successes / n;
        var z2 = Z * Z;
        var centre = p + z2 / (2 * n);
        var margin = Z * Math.Sqrt(p * (1 - p) / n + z2 / (4 * n * n));
        var bound = (centre - margin) / (1 + z2 / n);
        return Math.Round((decimal)Math.Max(0d, bound), 6);
    }
}
