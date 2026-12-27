using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Serialization;
using Meridian.Contracts.Ledger;
using Meridian.Ledger;
using Meridian.Storage.Ledger;
using static Meridian.Contracts.Text.TextPrimitives;

namespace Meridian.FinancialOperations.Ledger;

/// <summary>
/// Defines creation and resolution of accounting policies and authority leases for consolidation.
/// </summary>
public interface IAccountingPolicyService
{
    Task<AccountingPolicyDto> CreatePolicyAsync(CreateAccountingPolicyRequest request, CancellationToken ct = default);

    /// <summary>Prevents policy mutation until the consolidation transaction has committed or rolled back.</summary>
    Task<IAsyncDisposable> AcquireConsolidationAuthorityLeaseAsync(CancellationToken ct = default)
        => Task.FromException<IAsyncDisposable>(new InvalidOperationException(
            "The accounting policy provider cannot retain consolidation authority through commit."));

    /// <summary>Restores a retained operator-authorized policy only when absent, and holds its exact content through commit.</summary>
    Task<IAsyncDisposable> AcquireRetainedPolicyAuthorityLeaseAsync(AccountingPolicyDto snapshot, CancellationToken ct = default)
        => Task.FromException<IAsyncDisposable>(new InvalidOperationException("The policy provider cannot retain exact persisted policy authority."));

    /// <summary>
    /// Resolves the one applicable policy. Throws <see cref="InvalidOperationException"/> when no policy
    /// applies or when the top-ranked policies tie; <see cref="ExplainResolutionAsync"/> gives the trace.
    /// </summary>
    Task<AccountingPolicyDto> ResolvePolicyAsync(AccountingPolicyQuery query, CancellationToken ct = default);

    /// <summary>Read-only decision trace for <see cref="ResolvePolicyAsync"/>; never mutates or selects for posting.</summary>
    Task<AccountingPolicyResolutionExplanationDto> ExplainResolutionAsync(AccountingPolicyQuery query, CancellationToken ct = default)
        => Task.FromException<AccountingPolicyResolutionExplanationDto>(
            new NotSupportedException("The accounting policy provider cannot explain policy resolution."));

    /// <summary>Explains the policy and rule using a single snapshot of the current policy versions.</summary>
    Task<AccountingPolicySelectionReportDto> ExplainSelectionAsync(AccountingPolicyQuery query, AccountingPolicyRuleSelectionRequestDto ruleRequest, CancellationToken ct = default)
        => Task.FromException<AccountingPolicySelectionReportDto>(
            new NotSupportedException("The accounting policy provider cannot explain policy and rule selection."));

    Task<IReadOnlyList<AccountingPolicyDto>> ListPoliciesAsync(AccountingBasisKindDto? accountingBasis = null, CancellationToken ct = default);
}

/// <summary>
/// Projects an accounting request into basis-specific journal results.
/// </summary>
public interface IAccountingBasisProjectionService
{
    Task<AccountingBasisProjectionResult> ProjectAsync(AccountingBasisProjectionRequest request, CancellationToken ct = default);
}

public sealed record AccountingBasisProjectionRequest(
    JournalEntry SourceEntry,
    Guid AggregateId,
    Guid PeriodId,
    AccountingBasisKindDto AccountingBasis = AccountingBasisKindDto.Primary,
    DateOnly? EffectiveDate = null,
    Guid? CommandId = null,
    Guid? CorrelationId = null,
    Guid? SourceEventId = null,
    Guid? SourceJournalEntryId = null,
    string? FundProfileId = null,
    Guid? FundStructureNodeId = null,
    string? InstrumentId = null,
    string? PolicyId = null,
    string? RuleId = null,
    string? RuleVersion = null,
    LedgerPostingKindDto PostingKind = LedgerPostingKindDto.Originating,
    LedgerAdjustmentApprovalMetadataDto? AdjustmentApproval = null,
    Guid? LedgerBookId = null,
    AccountingPostingCommandDto? PostingCommand = null,
    string? PolicyVersion = null);

public sealed record AccountingBasisProjectionResult(
    AccountingPolicyDto Policy,
    LedgerJournalEntryWrite Write);

/// <summary>
/// Maintains accounting policies and resolves applicable rules under mutation and authority leases.
/// </summary>
public sealed class AccountingPolicyService : IAccountingPolicyService
{
    private readonly ConcurrentDictionary<string, AccountingPolicyDto> _policies = new(StringComparer.OrdinalIgnoreCase);
    private readonly SemaphoreSlim _consolidationAuthorityGate = new(1, 1);

    private readonly TimeProvider _timeProvider;

    public AccountingPolicyService()
        : this(TimeProvider.System)
    {
    }

    /// <param name="timeProvider">
    /// Supplies "now" when a query does not carry an explicit effective date. Injecting it is what
    /// makes the undated-query path testable at a period boundary rather than only on whatever day
    /// the suite happens to run.
    /// </param>
    public AccountingPolicyService(TimeProvider timeProvider)
    {
        ArgumentNullException.ThrowIfNull(timeProvider);
        _timeProvider = timeProvider;

        foreach (var policy in BuildDefaultPolicies())
        {
            _policies[Key(policy.AccountingBasis, policy.PolicyId, policy.Version)] = policy;
        }
    }

    public async Task<IAsyncDisposable> AcquireConsolidationAuthorityLeaseAsync(CancellationToken ct = default)
    {
        await _consolidationAuthorityGate.WaitAsync(ct).ConfigureAwait(false);
        return new ConsolidationAuthorityLease(_consolidationAuthorityGate);
    }

    public async Task<IAsyncDisposable> AcquireRetainedPolicyAuthorityLeaseAsync(AccountingPolicyDto snapshot, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        var lease = await AcquireConsolidationAuthorityLeaseAsync(ct).ConfigureAwait(false);
        try
        {
            var key = Key(snapshot.AccountingBasis, RequireText(snapshot.PolicyId, nameof(snapshot.PolicyId)), RequireText(snapshot.Version, nameof(snapshot.Version)));
            var canonical = JsonSerializer.Serialize(snapshot with { CreatedAt = default }, AccountingPolicySnapshotJsonContext.Default.AccountingPolicyDto);
            if (_policies.TryGetValue(key, out var current))
            {
                if (JsonSerializer.Serialize(current with { CreatedAt = default }, AccountingPolicySnapshotJsonContext.Default.AccountingPolicyDto) != canonical)
                    throw new InvalidOperationException("The current accounting policy differs from the immutable operator-authorized snapshot; activate a new version and grant.");
            }
            else
            {
                // A persisted grant supplies authority to restore this exact policy after restart.
                // It cannot overwrite a different policy under an existing version key.
                _policies[key] = JsonSerializer.Deserialize(JsonSerializer.Serialize(snapshot, AccountingPolicySnapshotJsonContext.Default.AccountingPolicyDto),
                    AccountingPolicySnapshotJsonContext.Default.AccountingPolicyDto)!;
            }
            return lease;
        }
        catch { await lease.DisposeAsync().ConfigureAwait(false); throw; }
    }

    public async Task<AccountingPolicyDto> CreatePolicyAsync(CreateAccountingPolicyRequest request, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        ArgumentNullException.ThrowIfNull(request);
        await using var authorityLease = await AcquireConsolidationAuthorityLeaseAsync(ct).ConfigureAwait(false);

        var policy = new AccountingPolicyDto(
            PolicyId: RequireText(request.PolicyId, nameof(request.PolicyId)),
            AccountingBasis: request.AccountingBasis,
            Version: RequireText(request.Version, nameof(request.Version)),
            DisplayName: RequireText(request.DisplayName, nameof(request.DisplayName)),
            EffectiveFrom: request.EffectiveFrom,
            EffectiveTo: request.EffectiveTo,
            IsDefault: request.IsDefault,
            RulesJson: string.IsNullOrWhiteSpace(request.RulesJson) ? "{}" : request.RulesJson.Trim(),
            CreatedAt: _timeProvider.GetUtcNow(),
            FundProfileId: NormalizeOptional(request.FundProfileId),
            FundStructureNodeId: request.FundStructureNodeId,
            InstrumentId: NormalizeOptional(request.InstrumentId),
            SourceEventId: request.SourceEventId,
            RulePack: NormalizeRulePack(request.RulePack, request.PolicyId, request.Version));

        if (policy.EffectiveTo is { } effectiveTo && effectiveTo < policy.EffectiveFrom)
            throw new ArgumentException(
                $"Accounting policy {policy.PolicyId}/{policy.Version} ends ({effectiveTo:yyyy-MM-dd}) before it begins ({policy.EffectiveFrom:yyyy-MM-dd}).",
                nameof(request));

        // Re-submitting identical content is idempotent. Replacing a retained version's content stays
        // possible by design: the authority lease serializes it against in-flight postings, and retained
        // automated-posting grants detect the divergence. Whether retained versions should become
        // immutable is an open governance decision, not decided here.
        var key = Key(policy.AccountingBasis, policy.PolicyId, policy.Version);
        if (_policies.TryGetValue(key, out var existing) && Canonical(existing) == Canonical(policy))
            return existing;

        _policies[key] = policy;
        return policy;
    }

    private static string Canonical(AccountingPolicyDto policy)
        => JsonSerializer.Serialize(policy with { CreatedAt = default }, AccountingPolicySnapshotJsonContext.Default.AccountingPolicyDto);

    public Task<AccountingPolicyDto> ResolvePolicyAsync(AccountingPolicyQuery query, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        ArgumentNullException.ThrowIfNull(query);
        var (explanation, selected) = Evaluate(query);
        if (selected is null)
            throw new InvalidOperationException(explanation.Summary);
        return Task.FromResult(selected);
    }

    public Task<AccountingPolicyResolutionExplanationDto> ExplainResolutionAsync(AccountingPolicyQuery query, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        ArgumentNullException.ThrowIfNull(query);
        return Task.FromResult(Evaluate(query).Explanation);
    }

    public Task<AccountingPolicySelectionReportDto> ExplainSelectionAsync(AccountingPolicyQuery query, AccountingPolicyRuleSelectionRequestDto ruleRequest, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        ArgumentNullException.ThrowIfNull(query);
        ArgumentNullException.ThrowIfNull(ruleRequest);
        var (explanation, selected) = Evaluate(query);
        var selection = selected is null ? null : AccountingPolicyRuleSelector.Select(selected, ruleRequest);
        return Task.FromResult(new AccountingPolicySelectionReportDto(explanation, selection));
    }

    /// <summary>
    /// The one evaluation behind both resolution and its explanation. Precedence: most specific scope,
    /// then the default flag, then the latest effective-from date (a later version supersedes an earlier
    /// open-ended one). Policies equal on all three are a configuration ambiguity: neither policy id
    /// spelling nor retention order decides which methodology books a journal.
    /// </summary>
    private (AccountingPolicyResolutionExplanationDto Explanation, AccountingPolicyDto? Selected) Evaluate(AccountingPolicyQuery query)
    {
        var fromClock = query.EffectiveDate is null;
        var effectiveDate = query.EffectiveDate ?? DateOnly.FromDateTime(_timeProvider.GetUtcNow().UtcDateTime);
        var snapshot = _policies.Values
            .OrderBy(static policy => policy.AccountingBasis)
            .ThenBy(static policy => policy.PolicyId, StringComparer.OrdinalIgnoreCase)
            .ThenBy(static policy => policy.Version, StringComparer.Ordinal)
            .ToArray();

        var applicable = new List<AccountingPolicyDto>();
        var exclusions = new Dictionary<AccountingPolicyDto, IReadOnlyList<string>>(ReferenceEqualityComparer.Instance);
        foreach (var policy in snapshot)
        {
            var reasons = ExclusionReasons(policy, query, effectiveDate);
            if (reasons.Count == 0)
                applicable.Add(policy);
            else
                exclusions[policy] = reasons;
        }

        var ranked = applicable
            .OrderByDescending(ScopeSpecificity)
            .ThenByDescending(static policy => policy.IsDefault)
            .ThenByDescending(static policy => policy.EffectiveFrom)
            .ToArray();
        var top = ranked.Length == 0
            ? []
            : ranked.TakeWhile(policy => SameRank(policy, ranked[0])).ToArray();
        var outcome = top.Length switch
        {
            0 => AccountingPolicyResolutionOutcomeDto.NoMatch,
            1 => AccountingPolicyResolutionOutcomeDto.Selected,
            _ => AccountingPolicyResolutionOutcomeDto.Ambiguous
        };
        var selected = outcome == AccountingPolicyResolutionOutcomeDto.Selected ? top[0] : null;

        var candidates = new List<AccountingPolicyResolutionCandidateDto>();
        foreach (var policy in ranked)
        {
            if (ReferenceEquals(policy, selected))
            {
                candidates.Add(Candidate(policy, AccountingPolicyCandidateStatusDto.Selected,
                    [$"Ranked first: scope specificity {ScopeSpecificity(policy)}, default {policy.IsDefault}, effective from {policy.EffectiveFrom:yyyy-MM-dd}."]));
            }
            else if (top.Contains(policy))
            {
                candidates.Add(Candidate(policy, AccountingPolicyCandidateStatusDto.Tied,
                    [$"Ties for first with {top.Length - 1} other applicable polic{(top.Length == 2 ? "y" : "ies")} on scope specificity, default flag and effective-from date."]));
            }
            else
            {
                candidates.Add(Candidate(policy, AccountingPolicyCandidateStatusDto.OutRanked, [OutRankedReason(policy, ranked[0])]));
            }
        }

        candidates.AddRange(snapshot.Where(exclusions.ContainsKey)
            .Select(policy => Candidate(policy, AccountingPolicyCandidateStatusDto.Excluded, exclusions[policy])));

        var summary = outcome switch
        {
            AccountingPolicyResolutionOutcomeDto.Selected =>
                $"Policy {selected!.PolicyId}/{selected.Version} applies to {query.AccountingBasis} basis on {effectiveDate:yyyy-MM-dd}.",
            AccountingPolicyResolutionOutcomeDto.Ambiguous =>
                $"Accounting policy resolution for {query.AccountingBasis} basis on {effectiveDate:yyyy-MM-dd} is ambiguous: " +
                $"{string.Join(", ", top.Select(static policy => $"{policy.PolicyId}/{policy.Version}"))} rank equally. " +
                "Pin a policy id and version, end-date one policy, or retain a more specific scope.",
            _ => $"No accounting policy is configured for {query.AccountingBasis} basis on {effectiveDate:yyyy-MM-dd} in the requested scope."
        };

        return (new AccountingPolicyResolutionExplanationDto(query, effectiveDate, fromClock, outcome, selected?.PolicyId, selected?.Version,
            candidates, PrecedenceOrder, summary), selected);
    }

    private static readonly IReadOnlyList<string> PrecedenceOrder =
    [
        "accounting basis, requested policy id and version, effective window and every scoped dimension must apply",
        "most specific scope (fund profile, fund structure node, instrument, source event)",
        "default policy over non-default",
        "latest effective-from date",
        "equal on all of the above: ambiguous, nothing selected"
    ];

    internal static bool SameRank(AccountingPolicyDto left, AccountingPolicyDto right)
        => ScopeSpecificity(left) == ScopeSpecificity(right)
           && left.IsDefault == right.IsDefault
           && left.EffectiveFrom == right.EffectiveFrom;

    private static string OutRankedReason(AccountingPolicyDto policy, AccountingPolicyDto leader)
    {
        if (ScopeSpecificity(policy) != ScopeSpecificity(leader))
            return $"Less specific scope ({ScopeSpecificity(policy)} scoped dimensions) than the leading policy ({ScopeSpecificity(leader)}).";
        if (policy.IsDefault != leader.IsDefault)
            return "Not a default policy, and an equally specific default policy applies.";
        return $"Effective from {policy.EffectiveFrom:yyyy-MM-dd}, superseded by a policy effective from {leader.EffectiveFrom:yyyy-MM-dd}.";
    }

    private static IReadOnlyList<string> ExclusionReasons(AccountingPolicyDto policy, AccountingPolicyQuery query, DateOnly effectiveDate)
    {
        var reasons = new List<string>();
        if (policy.AccountingBasis != query.AccountingBasis)
            reasons.Add($"Accounting basis {policy.AccountingBasis} differs from requested {query.AccountingBasis}.");
        if (!string.IsNullOrWhiteSpace(query.PolicyId)
            && !string.Equals(policy.PolicyId, query.PolicyId.Trim(), StringComparison.OrdinalIgnoreCase))
            reasons.Add($"Policy id differs from requested '{query.PolicyId.Trim()}'.");
        if (!string.IsNullOrWhiteSpace(query.PolicyVersion)
            && !string.Equals(policy.Version, query.PolicyVersion, StringComparison.Ordinal))
            reasons.Add($"Version differs from requested '{query.PolicyVersion}'.");
        if (policy.EffectiveFrom > effectiveDate)
            reasons.Add($"Not yet effective: begins {policy.EffectiveFrom:yyyy-MM-dd}.");
        if (policy.EffectiveTo is { } end && effectiveDate > end)
            reasons.Add($"No longer effective: ended {end:yyyy-MM-dd}.");
        if (!MatchesOptionalTextScope(policy.FundProfileId, query.FundProfileId))
            reasons.Add($"Scoped to fund profile '{policy.FundProfileId}'.");
        if (!MatchesOptionalScope(policy.FundStructureNodeId, query.FundStructureNodeId))
            reasons.Add($"Scoped to fund structure node {policy.FundStructureNodeId:D}.");
        if (!MatchesOptionalTextScope(policy.InstrumentId, query.InstrumentId))
            reasons.Add($"Scoped to instrument '{policy.InstrumentId}'.");
        if (!MatchesOptionalScope(policy.SourceEventId, query.SourceEventId))
            reasons.Add($"Scoped to source event {policy.SourceEventId:D}.");
        return reasons;
    }

    private static AccountingPolicyResolutionCandidateDto Candidate(
        AccountingPolicyDto policy,
        AccountingPolicyCandidateStatusDto status,
        IReadOnlyList<string> reasons)
        => new(policy.PolicyId, policy.Version, policy.AccountingBasis, policy.DisplayName, policy.EffectiveFrom, policy.EffectiveTo,
            policy.IsDefault, ScopeSpecificity(policy), status, reasons, policy.FundProfileId, policy.FundStructureNodeId,
            policy.InstrumentId, policy.SourceEventId);

    public Task<IReadOnlyList<AccountingPolicyDto>> ListPoliciesAsync(AccountingBasisKindDto? accountingBasis = null, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        var results = _policies.Values
            .Where(policy => accountingBasis is null || policy.AccountingBasis == accountingBasis.Value)
            .OrderBy(static policy => policy.AccountingBasis)
            .ThenBy(static policy => policy.PolicyId, StringComparer.OrdinalIgnoreCase)
            .ThenBy(static policy => policy.Version, StringComparer.OrdinalIgnoreCase)
            .ToArray();
        return Task.FromResult<IReadOnlyList<AccountingPolicyDto>>(results);
    }

    private sealed class ConsolidationAuthorityLease(SemaphoreSlim gate) : IAsyncDisposable
    {
        private SemaphoreSlim? _gate = gate;

        public ValueTask DisposeAsync()
        {
            Interlocked.Exchange(ref _gate, null)?.Release();
            return ValueTask.CompletedTask;
        }
    }

    private static IReadOnlyList<AccountingPolicyDto> BuildDefaultPolicies()
    {
        var createdAt = DateTimeOffset.Parse("2026-01-01T00:00:00Z");
        var start = new DateOnly(1900, 1, 1);
        return
        [
            Default(AccountingBasisKindDto.Primary, "legacy-v1", "legacy-v1", "Legacy primary ledger policy", AccountingTreatmentKindDto.General),
            Default(AccountingBasisKindDto.Gaap, "gaap-default-v1", "v1", "Default GAAP basis policy", AccountingTreatmentKindDto.Accrual),
            Default(AccountingBasisKindDto.Cash, "cash-default-v1", "v1", "Default cash basis policy", AccountingTreatmentKindDto.General),
            Default(AccountingBasisKindDto.Tax, "tax-default-v1", "v1", "Default tax basis policy", AccountingTreatmentKindDto.TaxLotRelief),
            Default(AccountingBasisKindDto.Statutory, "stat-default-v1", "v1", "Default statutory basis policy", AccountingTreatmentKindDto.General),
            new AccountingPolicyDto("consolidation-v1", AccountingBasisKindDto.Primary, "w10-v1",
                "Two-entity same-currency receivable/payable consolidation", start, null, false, "{}", createdAt,
                RulePack: new AccountingPolicyRulePackDto("consolidation.rules", "w10-v1",
                [new AccountingPolicyRuleDto("consolidation.receivable-payable", AccountingTreatmentKindDto.ConsolidationElimination,
                    RuleVersion: "w10-v1", SourceEventType: "Consolidation", JournalTemplateId: "intercompany-receivable-payable-v1",
                    RequiresEvidence: true, RequiresApproval: true, AllowsAutoPosting: false,
                    Description: "Two directly wholly owned entities; Primary basis; same currency; reciprocal receivable/payable only.")])),
            Consolidation(2, "Role-based multi-entity receivable/payable consolidation"),
            Consolidation(3, "Governed whole-book FX and multi-entity consolidation"),
            Consolidation(4, "Governed FX and intercompany balance/income elimination"),
            Consolidation(5, "Majority-owned members consolidated in full with governed FX and balance/income elimination")
        ];

        AccountingPolicyDto Consolidation(int version, string displayName)
        {
            var key = $"w10-v{version}";
            var rules = new List<AccountingPolicyRuleDto>
            {
                new("consolidation.receivable-payable", AccountingTreatmentKindDto.ConsolidationElimination, key,
                    "Consolidation", $"intercompany-receivable-payable-v{version}", true, true, false)
            };
            if (version >= 4)
                rules.Add(new("consolidation.revenue-expense", AccountingTreatmentKindDto.ConsolidationElimination, key,
                    "Consolidation", "intercompany-revenue-expense-v1", true, true, false));
            return new($"consolidation-v{version}", AccountingBasisKindDto.Primary, key, displayName, start, null,
                false, "{}", createdAt, RulePack: new("consolidation.rules", key, rules));
        }

        AccountingPolicyDto Default(
            AccountingBasisKindDto basis,
            string policyId,
            string version,
            string displayName,
            AccountingTreatmentKindDto treatmentKind) =>
            new(
                policyId,
                basis,
                version,
                displayName,
                start,
                EffectiveTo: null,
                IsDefault: true,
                RulesJson: "{}",
                CreatedAt: createdAt,
                RulePack: BuildDefaultRulePack(policyId, version, treatmentKind));
    }

    private static string Key(AccountingBasisKindDto basis, string policyId, string version)
        => $"{basis}:{policyId}:{version}";

    private static bool MatchesOptionalScope(Guid? policyScope, Guid? queryScope)
        => policyScope is null || (queryScope.HasValue && policyScope.Value == queryScope.Value);

    private static bool MatchesOptionalTextScope(string? policyScope, string? queryScope)
        => string.IsNullOrWhiteSpace(policyScope)
           || (!string.IsNullOrWhiteSpace(queryScope)
               && string.Equals(policyScope, queryScope.Trim(), StringComparison.OrdinalIgnoreCase));

    private static int ScopeSpecificity(AccountingPolicyDto policy)
        => (string.IsNullOrWhiteSpace(policy.FundProfileId) ? 0 : 1)
           + (policy.FundStructureNodeId.HasValue ? 1 : 0)
           + (string.IsNullOrWhiteSpace(policy.InstrumentId) ? 0 : 1)
           + (policy.SourceEventId.HasValue ? 1 : 0);

    private static string RequireText(string value, string parameterName)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            throw new ArgumentException($"{parameterName} is required.", parameterName);
        }

        return value.Trim();
    }

    internal static AccountingPolicyRulePackDto NormalizeRulePack(
        AccountingPolicyRulePackDto? rulePack,
        string policyId,
        string version)
    {
        var normalizedPolicyId = RequireText(policyId, nameof(policyId));
        var normalizedVersion = RequireText(version, nameof(version));
        if (rulePack is null)
        {
            return BuildDefaultRulePack(normalizedPolicyId, normalizedVersion, AccountingTreatmentKindDto.General);
        }

        var rulePackId = RequireText(rulePack.RulePackId, nameof(rulePack.RulePackId));
        var rulePackVersion = RequireText(rulePack.RulePackVersion, nameof(rulePack.RulePackVersion));
        var seenRuleIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var rules = new List<AccountingPolicyRuleDto>();
        foreach (var rule in rulePack.Rules ?? [])
        {
            ArgumentNullException.ThrowIfNull(rule);
            var ruleId = RequireText(rule.RuleId, nameof(rule.RuleId));
            if (!seenRuleIds.Add(ruleId))
            {
                throw new ArgumentException($"Accounting policy rule '{ruleId}' is duplicated.", nameof(rulePack));
            }

            rules.Add(rule with
            {
                RuleId = ruleId,
                RuleVersion = string.IsNullOrWhiteSpace(rule.RuleVersion) ? rulePackVersion : rule.RuleVersion.Trim(),
                SourceEventType = NormalizeOptional(rule.SourceEventType),
                JournalTemplateId = NormalizeOptional(rule.JournalTemplateId),
                Description = NormalizeOptional(rule.Description),
                Tags = rule.Tags?.Where(static tag => !string.IsNullOrWhiteSpace(tag)).Select(static tag => tag.Trim()).Distinct(StringComparer.OrdinalIgnoreCase).ToArray()
            });
        }

        if (rules.Count == 0)
        {
            throw new ArgumentException("Accounting policy rule pack must contain at least one rule.", nameof(rulePack));
        }

        return new AccountingPolicyRulePackDto(
            rulePackId,
            rulePackVersion,
            rules,
            NormalizeOptional(rulePack.Description));
    }

    private static AccountingPolicyRulePackDto BuildDefaultRulePack(
        string policyId,
        string version,
        AccountingTreatmentKindDto treatmentKind)
    {
        var ruleId = $"{policyId}.default";
        return new AccountingPolicyRulePackDto(
            $"{policyId}.rules",
            version,
            [
                new AccountingPolicyRuleDto(
                    ruleId,
                    treatmentKind,
                    RuleVersion: version,
                    SourceEventType: "ManualJournalEntry",
                    RequiresEvidence: true,
                    RequiresApproval: true,
                    AllowsAutoPosting: false,
                    Description: "Default governed journal treatment. Legacy JSON rules remain available for compatibility.")
            ]);
    }
}

/// <summary>
/// Builds accounting-basis projections using the resolved accounting policy.
/// </summary>
public sealed class AccountingBasisProjectionService(IAccountingPolicyService accountingPolicyService) : IAccountingBasisProjectionService
{
    private readonly IAccountingPolicyService _accountingPolicyService =
        accountingPolicyService ?? throw new ArgumentNullException(nameof(accountingPolicyService));

    public async Task<AccountingBasisProjectionResult> ProjectAsync(AccountingBasisProjectionRequest request, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(request.SourceEntry);

        var policy = await _accountingPolicyService.ResolvePolicyAsync(
                new AccountingPolicyQuery(
                    request.AccountingBasis,
                    request.EffectiveDate,
                    request.PolicyId,
                    request.FundProfileId,
                    request.FundStructureNodeId,
                    request.InstrumentId,
                    request.SourceEventId,
                    request.PolicyVersion),
                ct)
            .ConfigureAwait(false);

        var write = new LedgerJournalEntryWrite(
            request.SourceEntry,
            request.AggregateId,
            request.PeriodId,
            request.CommandId,
            request.CorrelationId,
            request.AccountingBasis,
            policy.PolicyId,
            policy.Version,
            request.RuleId,
            request.RuleVersion ?? policy.Version,
            request.SourceEventId,
            request.SourceJournalEntryId,
            request.PostingKind,
            request.AdjustmentApproval,
            request.PostingCommand,
            request.LedgerBookId);

        return new AccountingBasisProjectionResult(policy, write);
    }
}

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase, UseStringEnumConverter = true)]
[JsonSerializable(typeof(AccountingPolicyDto))]
internal sealed partial class AccountingPolicySnapshotJsonContext : JsonSerializerContext
{
}
