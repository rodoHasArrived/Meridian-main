using System.Text.Json.Serialization;
using Meridian.Core.ReferenceData;
using Meridian.Contracts.Workstation;
using Meridian.Contracts.Ledger;
using Meridian.FinancialOperations.Reconciliation;

namespace Meridian.FinancialOperations.AccountingClassification;

/// <summary>One independently authorized rule book. The period belongs to a decision, not the book.</summary>
public sealed record ClassificationSubject(
    string TenantId, string CompanyId, string FundProfileId, Guid LedgerBookId, Guid FundAccountId, Guid EntityId)
{
    public static ClassificationSubject From(string tenant, string company, CloseReadinessScopeDto scope)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(tenant);
        ArgumentException.ThrowIfNullOrWhiteSpace(company);
        ArgumentException.ThrowIfNullOrWhiteSpace(scope.FundProfileId);
        if (scope.LedgerBookId is not { } book || book == Guid.Empty || scope.FundAccountId is not { } account
            || account == Guid.Empty || !Guid.TryParse(scope.EntityId, out var entity) || entity == Guid.Empty)
            throw new ArgumentException("Select a fund, account, entity and ledger book.");
        return new(tenant.Trim(), company.Trim(), scope.FundProfileId.Trim(), book, account, entity);
    }

    public CloseReadinessScopeDto ForPeriod(Guid periodId) =>
        new(FundProfileId, LedgerBookId, FundAccountId, EntityId.ToString("D"), periodId.ToString("D"));
}

/// <summary>The supported accounting projectors. A rule can never provide arbitrary journal lines.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<StatementTreatment>))]
public enum StatementTreatment
{
    CashInterest,
    DividendDeclaration,
    DividendReceipt,
    Commission,
    WithholdingTax,
    InternalTransfer,
    BorrowFee,
    PaymentInLieu
}

[JsonConverter(typeof(JsonStringEnumConverter<AccountingRuleState>))]
public enum AccountingRuleState { Draft, Approved, Superseded, Retired }

/// <summary>Predicates are conjunctive. No user code, regular expressions, or unrestricted GL paths are accepted.</summary>
public sealed record AccountingRuleDefinition(
    string Institution,
    string TransactionType,
    string Description,
    bool Prefix,
    string Currency,
    bool Inflow,
    StatementTreatment Treatment,
    int Priority,
    DateOnly EffectiveFrom,
    DateOnly? EffectiveThrough = null,
    Guid? SecurityId = null,
    string? PolicyId = null)
{
    internal StatementClassificationRule Candidate(Guid id, int revision) =>
        new(id.ToString("D"), revision, StatementClassificationRuleStatus.Candidate, TransactionType, Currency,
            Inflow ? StatementMovementDirection.Inflow : StatementMovementDirection.Outflow, Treatment.ToString(),
            DescriptionExact: Prefix ? null : Description, DescriptionPrefix: Prefix ? Description : null);

    internal bool MatchesContext(string institution, Guid? securityId, string policyId) =>
        string.Equals(Institution, institution.Trim(), StringComparison.OrdinalIgnoreCase)
        && (SecurityId is null || SecurityId == securityId)
        && (PolicyId is null || string.Equals(PolicyId, policyId, StringComparison.Ordinal));

    internal bool Overlaps(AccountingRuleDefinition other)
    {
        if (EffectiveThrough < other.EffectiveFrom || other.EffectiveThrough < EffectiveFrom ||
            !string.Equals(Institution, other.Institution, StringComparison.OrdinalIgnoreCase)
            || TransactionType != other.TransactionType || Currency != other.Currency || Inflow != other.Inflow ||
            (SecurityId.HasValue && other.SecurityId.HasValue && SecurityId != other.SecurityId) ||
            (PolicyId is not null && other.PolicyId is not null && PolicyId != other.PolicyId))
            return false;
        return Description == other.Description
            || (Prefix && other.Description.StartsWith(Description, StringComparison.Ordinal))
            || (other.Prefix && Description.StartsWith(other.Description, StringComparison.Ordinal));
    }
}

public sealed record AccountingRuleRevision(
    Guid RuleId, int Revision, AccountingRuleState State, AccountingRuleDefinition Definition,
    string Author, DateTimeOffset CreatedAtUtc, string Reason, string EvidenceId,
    StatementRulePromotionRecord? Approval = null, DateOnly? RetiredFrom = null)
{
    public bool Applies(DateOnly date) => Approval is not null && State != AccountingRuleState.Draft
        && date >= Definition.EffectiveFrom
        && (Definition.EffectiveThrough is null || date <= Definition.EffectiveThrough)
        && (RetiredFrom is null || date < RetiredFrom);

    internal StatementClassificationRule AsRule() =>
        Definition.Candidate(RuleId, Revision) with { Status = StatementClassificationRuleStatus.Promoted, Promotion = Approval };
}

/// <summary>History for promotion comes from retained, explicitly adjudicated source observations.</summary>
public sealed record AccountingAdjudication(
    string EconomicId, string RevisionId, string Institution, Guid? SecurityId, string PolicyId,
    StatementMovementForClassification Movement, StatementTreatment Treatment);

/// <summary>
/// The journal treatment supplies the account pair. Rule promotion retains the existing Wilson replay floor
/// and an independent approval. Supersession closes the prior applicability window without rewriting its approval.
/// </summary>
public static class AccountingRuleBook
{
    public static AccountingRuleRevision Draft(IReadOnlyList<AccountingRuleRevision> rules, Guid id,
        AccountingRuleDefinition definition, string author, string reason, string evidenceId, DateTimeOffset now)
    {
        if (id == Guid.Empty)
            throw new ArgumentException("A rule identity is required.");
        ArgumentNullException.ThrowIfNull(definition);
        var revisions = rules.Where(r => r.RuleId == id).ToArray();
        var version = checked(revisions.Select(r => r.Revision).DefaultIfEmpty().Max() + 1);
        var normalized = definition with
        {
            Institution = Text(definition.Institution, 128),
            TransactionType = StatementClassificationRule.Normalize(Text(definition.TransactionType, 80)),
            Currency = Text(definition.Currency, 3).ToUpperInvariant(),
            Description = StatementClassificationRule.Normalize(Text(definition.Description, 256)),
            PolicyId = string.IsNullOrWhiteSpace(definition.PolicyId) ? null : Text(definition.PolicyId, 128)
        };
        if (!Enum.IsDefined(normalized.Treatment) || normalized.SecurityId == Guid.Empty ||
            !CurrencyCodeCatalog.TryNormalizeRecognized(normalized.Currency, out _) ||
            normalized.Priority is < 1 or > 1000 || normalized.EffectiveFrom == default ||
            normalized.EffectiveThrough < normalized.EffectiveFrom)
            throw new ArgumentException("Use a valid treatment, currency, priority (1–1000), instrument and effective window.");
        if (normalized.Treatment != StatementTreatment.InternalTransfer &&
            normalized.Inflow != (normalized.Treatment is StatementTreatment.CashInterest or
                StatementTreatment.DividendDeclaration or StatementTreatment.DividendReceipt))
            throw new ArgumentException("The cash direction conflicts with the treatment.");
        if (normalized.Candidate(id, version).Validate() is { Count: > 0 } invalid)
            throw new ArgumentException(string.Join(" ", invalid));

        return new(id, version, AccountingRuleState.Draft, normalized, Text(author, 256), now,
            Text(reason, 512), Text(evidenceId, 512));
    }

    public static StatementRulePromotionDecision Replay(
        AccountingRuleRevision candidate, IEnumerable<AccountingAdjudication> history) =>
        StatementRulePromotionGate.Evaluate(
            candidate.Definition.Candidate(candidate.RuleId, candidate.Revision), Matches(candidate, history));

    public static IReadOnlyList<AccountingRuleRevision> Approve(
        IReadOnlyList<AccountingRuleRevision> rules, Guid id, int revision, string reviewer,
        DateTimeOffset now, IEnumerable<AccountingAdjudication> history, bool singlePerson = false)
    {
        var candidate = Required(rules, id, revision, AccountingRuleState.Draft);
        reviewer = Text(reviewer, 256);
        var selfAttested = SelfAttestedStep.SamePerson(candidate.Author, reviewer);
        if (selfAttested && !singlePerson)
            throw new UnauthorizedAccessException("A different reviewer must approve this rule.");
        if (rules.Any(r => r.RuleId == id && r.Revision > revision))
            throw new InvalidOperationException("Only the latest draft may be approved.");
        var definition = candidate.Definition;
        if (rules.Any(r => r.RuleId != id && r.Approval is not null
                && (r.RetiredFrom is null || definition.EffectiveFrom < r.RetiredFrom)
                && r.Definition.Treatment != definition.Treatment && definition.Overlaps(r.Definition)))
            throw new InvalidOperationException("Another approved rule can match the same source with a different treatment.");
        var prior = rules.SingleOrDefault(r => r.RuleId == id && r.State == AccountingRuleState.Approved);
        if (rules.Any(r => r.RuleId == id && r.Approval is not null &&
            (definition.EffectiveFrom <= r.Definition.EffectiveFrom || definition.EffectiveFrom < r.RetiredFrom)))
            throw new InvalidOperationException("A replacement must preserve the earlier effective window.");

        var promoted = StatementRulePromotionGate.Promote(definition.Candidate(id, revision), Matches(candidate, history), reviewer, now);
        var changes = new List<AccountingRuleRevision>();
        if (prior is not null)
            changes.Add(prior with { State = AccountingRuleState.Superseded, RetiredFrom = definition.EffectiveFrom });
        changes.Add(candidate with { State = AccountingRuleState.Approved, Approval = promoted.Promotion! with { SelfAttested = selfAttested } });
        return changes;
    }

    public static AccountingRuleRevision Retire(IReadOnlyList<AccountingRuleRevision> rules, Guid id, int revision, DateOnly from)
    {
        var current = rules.SingleOrDefault(r => r.RuleId == id && r.Revision == revision)
            ?? throw new InvalidOperationException("The selected rule revision is unavailable.");
        if (current.State is not (AccountingRuleState.Approved or AccountingRuleState.Draft)
            || from < current.Definition.EffectiveFrom)
            throw new InvalidOperationException("Retire a current revision on or after its effective date.");
        return current with { State = AccountingRuleState.Retired, RetiredFrom = from };
    }

    private static IEnumerable<AdjudicatedStatementMovement> Matches(
        AccountingRuleRevision candidate, IEnumerable<AccountingAdjudication> history) =>
        history.GroupBy(h => h.EconomicId, StringComparer.Ordinal).Select(g => g.Last())
            .Where(h => candidate.Definition.MatchesContext(h.Institution, h.SecurityId, h.PolicyId))
            .Select(h => new AdjudicatedStatementMovement(h.Movement, h.Treatment.ToString()));

    private static AccountingRuleRevision Required(IReadOnlyList<AccountingRuleRevision> rules,
        Guid id, int revision, AccountingRuleState state) =>
        rules.SingleOrDefault(r => r.RuleId == id && r.Revision == revision && r.State == state)
        ?? throw new InvalidOperationException("The selected rule revision or lifecycle state has changed.");

    internal static string Text(string value, int length)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(value);
        if (value.Length > length || value.Any(char.IsControl))
            throw new ArgumentException($"Use up to {length} printable characters.");
        return value.Trim();
    }
}
