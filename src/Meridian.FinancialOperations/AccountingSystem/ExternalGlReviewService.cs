using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Serialization;
using Meridian.Contracts.AccountingSystem;
using Meridian.Contracts.Integrity;
using Meridian.Contracts.Ledger;
using Meridian.Contracts.Tenancy;
using Meridian.Storage.Ledger;

namespace Meridian.FinancialOperations.AccountingSystem;

/// <summary>
/// A read-only comparison with the external system. Certification governs local review and
/// download only. Posting destinations, OAuth credentials and posting workers are never modified.
/// </summary>
public sealed partial class ExternalGlReviewService(
    AccountingSystemIntegrationService integration,
    AccountingSystemIntegrationStateStore store,
    ILedgerJournalStore? journal = null)
{
    private const string Policies = "review-policies";
    private static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter() }
    };
    private ILedgerJournalStore Ledger => journal
        ?? throw new InvalidOperationException("External GL review requires a durable journal.");

    private static string Digest<T>(T value) => Sha256Digest.Compute(JsonSerializer.SerializeToUtf8Bytes(value, Options));

    private static string ScopeKey(ExternalGlReviewScope scope)
    {
        AccountingSystemIntegrationService.RequireReviewScope(scope);
        if (!TenantReadPredicate.IsResolvedTenant(scope.TenantId) || !TenantReadPredicate.IsResolvedTenant(scope.CompanyId))
            throw new InvalidOperationException("Select an owned company before reviewing the external GL.");
        return Digest(new
        {
            tenant = scope.TenantId.ToUpperInvariant(),
            company = scope.CompanyId.ToUpperInvariant(),
            provider = scope.ProviderId.ToUpperInvariant(),
            fund = scope.FundProfileId.ToUpperInvariant(),
            scope.LedgerBookId
        });
    }

    private static string Text(string? value, string label, int limit = 256)
    {
        if (string.IsNullOrWhiteSpace(value) || value.Length > limit || value.Any(char.IsControl))
            throw new ArgumentException($"Provide a valid {label}.");
        return value.Trim();
    }

    private async Task<LedgerBookRecord> BookAsync(ExternalGlReviewScope scope, CancellationToken ct)
    {
        _ = ScopeKey(scope);
        var book = await Ledger.GetLedgerBookAsync(scope.LedgerBookId, ct).ConfigureAwait(false);
        if (book is null || book.LedgerBookId != scope.LedgerBookId ||
            !string.Equals(book.FundProfileId, scope.FundProfileId, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Select a ledger book belonging to this fund.");
        return book;
    }

    private static string ChartHash(AccountingSystemImportDetailDto detail) => Digest(detail.ChartAccounts
        .OrderBy(row => row.ExternalAccountId, StringComparer.Ordinal)
        .Select(row => new { row.ExternalAccountId, row.AccountCode, row.AccountType, row.Currency, row.IsActive, row.ParentExternalAccountId }));

    private ConcurrentDictionary<string, T> Read<T>(string collection)
        => new(store.Load<T>(collection, Options), StringComparer.OrdinalIgnoreCase);

    public IReadOnlyList<ExternalGlPolicyDto> ListPolicies(ExternalGlReviewScope scope)
        => Read<ExternalGlPolicyDto[]>(Policies).GetValueOrDefault(ScopeKey(scope)) ?? [];

    public async Task<ExternalGlPolicyDto> DraftAsync(ExternalGlReviewScope scope,
        ExternalGlPolicyDraftDto draft, string actor, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(draft);
        actor = Text(actor, "preparer");
        var book = await BookAsync(scope, ct).ConfigureAwait(false);
        if (draft.EffectiveFrom == default || draft.EffectiveFrom > draft.EffectiveThrough)
            throw new ArgumentException("Provide a complete effective period for the mapping.");
        if (draft.RequiredForClose && string.Equals(scope.ProviderId, TrialBalanceFileSchema.ProviderId, StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("A trial balance file alone cannot prove journal completeness for close.");
        var chart = Import(scope, draft.ChartRevisionId);
        if (draft.RequiredForClose)
            await ValidateRequiredCoverageAsync(scope, chart, book, draft.EffectiveFrom, draft.EffectiveThrough, ct).ConfigureAwait(false);
        var connection = await VerifyConnectionAsync(scope, chart, ct).ConfigureAwait(false);
        var rules = NormalizeAccounts(draft.Accounts, chart, book.BaseCurrency);
        var groups = NormalizeGroups(draft.Groups, rules, chart);
        if (groups != null && !draft.RequiredForClose)
            await ValidatePeriodBoundariesAsync(scope, draft.EffectiveFrom, draft.EffectiveThrough, ct).ConfigureAwait(false);
        var dimensions = NormalizeDimensions(scope.ProviderId, draft.Dimensions);
        var key = ScopeKey(scope);
        var rows = Read<ExternalGlPolicyDto[]>(Policies);
        var prior = rows.GetValueOrDefault(key) ?? [];
        var id = Digest(new
        {
            key,
            connection,
            draft.ChartRevisionId,
            name = Text(draft.DisplayName, "profile name"),
            draft.EffectiveFrom,
            draft.EffectiveThrough,
            draft.RequiredForClose,
            rules,
            groups,
            dimensions,
            actor,
            draft.SupersedesId,
            book.AccountingBasis,
            book.AccountingPolicyId,
            book.AccountingPolicyVersion
        });
        if (prior.SingleOrDefault(row => row.PolicyId == id) is { } existing)
            return existing;
        var now = DateTimeOffset.UtcNow;
        var profile = new ExternalGlMappingProfileDto(id, scope.ProviderId, draft.DisplayName.Trim(), now, dimensions, rules);
        var policy = new ExternalGlPolicyDto(id, scope, connection, draft.EffectiveFrom, draft.EffectiveThrough,
            draft.RequiredForClose, draft.ChartRevisionId, ChartHash(chart), book.BaseCurrency, book.AccountingBasis,
            book.AccountingPolicyId, book.AccountingPolicyVersion, profile, actor, now, draft.SupersedesId, Groups: groups);
        CheckOverlap(policy, prior);
        await store.RetainAsync<ExternalGlPolicyDto[]>(Policies, rows, key, [.. prior, policy], Options, ct).ConfigureAwait(false);
        return policy;
    }

    public async Task<ExternalGlPolicyDto> CertifyAsync(ExternalGlReviewScope scope, ExternalGlPolicyCertificationDto request,
        string actor, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        actor = Text(actor, "reviewer");
        var evidence = Text(request.ApprovalEvidence, "review evidence reference");
        var book = await BookAsync(scope, ct).ConfigureAwait(false);
        var key = ScopeKey(scope);
        var rows = Read<ExternalGlPolicyDto[]>(Policies);
        var prior = rows.GetValueOrDefault(key) ?? [];
        var policy = prior.SingleOrDefault(p => p.PolicyId == request.PolicyId)
            ?? throw new InvalidOperationException("Select a retained draft for this book and provider.");
        if (string.Equals(policy.PreparedBy, actor, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Another operator must review and certify the mapping.");
        if (policy.Profile.CertificationState != AccountingCertificationStateDto.Draft)
        {
            if (IsCertified(policy) && policy.CertifiedBy == actor && policy.ApprovalEvidence == evidence)
                return policy;
            throw new InvalidOperationException("The selected mapping is no longer a draft.");
        }
        CheckOverlap(policy, prior);
        var import = Import(scope, policy.ChartRevisionId);
        if (policy.RequiredForClose)
            await ValidateRequiredCoverageAsync(scope, import, book, policy.EffectiveFrom, policy.EffectiveThrough, ct).ConfigureAwait(false);
        else if (policy.Groups is { Count: > 0 })
            await ValidatePeriodBoundariesAsync(scope, policy.EffectiveFrom, policy.EffectiveThrough, ct).ConfigureAwait(false);
        var connection = await VerifyConnectionAsync(scope, import, ct).ConfigureAwait(false);
        ValidatePolicy(policy, scope, book, connection, import);
        var now = DateTimeOffset.UtcNow;
        var certified = policy with
        {
            CertifiedBy = actor,
            CertifiedAtUtc = now,
            ApprovalEvidence = evidence,
            Profile = policy.Profile with
            {
                UpdatedAtUtc = now,
                CertificationState = AccountingCertificationStateDto.Certified,
                DimensionMappings = policy.Profile.DimensionMappings.Select(row =>
                    row with { CertificationState = AccountingCertificationStateDto.Certified }).ToArray()
            }
        };
        var next = prior.Select(row => row.PolicyId == policy.PolicyId ? certified
            : row.PolicyId == policy.SupersedesId
                ? row with { Profile = row.Profile with { CertificationState = AccountingCertificationStateDto.Superseded } }
                : row).ToArray();
        await using var write = await integration.EnterReviewMutationAsync(scope, policy.EffectiveFrom,
            policy.EffectiveThrough, false, ct).ConfigureAwait(false);
        await store.RetainAsync(Policies, rows, key, next, Options, ct).ConfigureAwait(false);
        return certified;
    }

    // Every currently supported complete posting feed attests accrual accounting only.
    private static bool SupportsAccrual(LedgerBookRecord book)
        => book.AccountingBasis is AccountingBasisKindDto.Primary or AccountingBasisKindDto.Gaap;

    private async Task ValidateRequiredCoverageAsync(ExternalGlReviewScope scope, AccountingSystemImportDetailDto import,
        LedgerBookRecord book, DateOnly start, DateOnly end, CancellationToken ct)
    {
        if (!SupportsAccrual(book))
            throw new ArgumentException("A required accrual ledger comparison needs a primary or GAAP accounting book.");
        if (!integration.HasJournalCoverage(scope, import, book.BaseCurrency))
            throw new ArgumentException("Import the complete journal population from a connected ledger before requiring close. Samples, previews and a trial balance file alone cannot prove journal completeness.");
        await ValidatePeriodBoundariesAsync(scope, start, end, ct).ConfigureAwait(false);
    }

    private async Task ValidatePeriodBoundariesAsync(ExternalGlReviewScope scope, DateOnly start, DateOnly end, CancellationToken ct)
    {
        var periods = await PeriodsAsync(scope, ct).ConfigureAwait(false);
        if (periods.Any(p => p.EndDate >= start && p.StartDate <= end && (p.StartDate < start || p.EndDate > end)))
            throw new ArgumentException("The mapping must cover every affected accounting period in full.");
    }

    private static bool IsCertified(ExternalGlPolicyDto policy)
        => policy.Profile.CertificationState == AccountingCertificationStateDto.Certified && policy.CertifiedAtUtc.HasValue
            && !string.IsNullOrWhiteSpace(policy.CertifiedBy) && !string.IsNullOrWhiteSpace(policy.ApprovalEvidence)
            && !string.Equals(policy.CertifiedBy, policy.PreparedBy, StringComparison.OrdinalIgnoreCase);

    private static void CheckOverlap(ExternalGlPolicyDto proposed, IReadOnlyList<ExternalGlPolicyDto> policies)
    {
        var active = policies.Where(IsCertified).ToArray();
        if (proposed.SupersedesId is { } id && !active.Any(row => row.PolicyId == id
            && row.EffectiveFrom == proposed.EffectiveFrom && row.EffectiveThrough == proposed.EffectiveThrough
            && (!row.RequiredForClose || proposed.RequiredForClose)))
            throw new InvalidOperationException("Replace an active policy for the same dates without weakening required close controls.");
        if (active.Any(row => row.PolicyId != proposed.SupersedesId && row.EffectiveFrom <= proposed.EffectiveThrough
            && proposed.EffectiveFrom <= row.EffectiveThrough))
            throw new InvalidOperationException("Certified mapping dates overlap. Select the exact version to replace.");
    }

    private AccountingSystemImportDetailDto Import(ExternalGlReviewScope scope, string revisionId)
        => integration.ReviewRevision(scope, revisionId)?.Import is { Summary.State: AccountingSystemImportStateDto.Imported } import
            ? import : throw new InvalidOperationException("Select an exact retained import from the same scope.");

    private async Task<string> VerifyConnectionAsync(ExternalGlReviewScope scope, AccountingSystemImportDetailDto import,
        CancellationToken ct)
    {
        var active = await integration.CurrentConnectionIdAsync(scope.ProviderId, ct).ConfigureAwait(false);
        if (active is null || import.Summary.SourceConnectionId != active)
            throw new InvalidOperationException("Refresh the chart from this provider company before review.");
        return active;
    }

    private static void ValidatePolicy(ExternalGlPolicyDto policy, ExternalGlReviewScope scope, LedgerBookRecord book,
        string connection, AccountingSystemImportDetailDto import)
    {
        if (ScopeKey(policy.Scope) != ScopeKey(scope) || policy.Basis != book.AccountingBasis
            || policy.AccountingPolicyId != book.AccountingPolicyId || policy.AccountingPolicyVersion != book.AccountingPolicyVersion
            || policy.Currency != book.BaseCurrency || policy.ConnectionId != connection
            || import.Summary.SourceConnectionId != connection || policy.ChartHash != ChartHash(import))
            throw new InvalidOperationException("The book, provider company or chart changed. Review the mapping before proceeding.");

        // A shared target from an older draft cannot acquire certified terms by implication.
        var mappings = policy.Profile.AccountMappings;
        if (policy.Groups is null)
        {
            if (mappings.Values.Distinct(StringComparer.Ordinal).Count() != mappings.Count)
                throw new InvalidOperationException("Replace the shared mapping with explicitly certified reconciliation groups.");
            return;
        }
        var rules = new SortedDictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var pair in mappings)
            rules.Add(pair.Key, pair.Value);
        var requests = policy.Groups.Select(g => new ExternalGlGroupRequestDto(g.ExternalAccountId, g.ReportingPurpose)).ToArray();
        if (Digest(NormalizeGroups(requests, rules, import)) != Digest(policy.Groups))
            throw new InvalidOperationException("Review and certify the complete group membership and accounting terms.");
    }

    private static SortedDictionary<string, string> NormalizeAccounts(IReadOnlyList<ExternalGlAccountRuleDto>? accounts,
        AccountingSystemImportDetailDto import, string currency)
    {
        if (accounts is not { Count: > 0 and <= 5000 })
            throw new ArgumentException("Provide one to 5000 account mappings.");
        var external = import.ChartAccounts.Where(r => r.IsActive && r.Currency == currency)
            .Select(r => r.ExternalAccountId).ToHashSet(StringComparer.Ordinal);
        if (import.ChartAccounts.Select(c => c.ExternalAccountId).Distinct(StringComparer.OrdinalIgnoreCase).Count() != import.ChartAccounts.Count)
            throw new InvalidOperationException("The provider chart has ambiguous account identities.");
        var rules = new SortedDictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var row in accounts)
        {
            ArgumentNullException.ThrowIfNull(row);
            var target = Text(row.ExternalAccountId, "provider account");
            if (!external.Contains(target) || !rules.TryAdd(Text(row.MeridianAccount, "ledger account"), target))
                throw new ArgumentException("Use one active book-currency target for each unique Meridian account.");
        }
        return rules;
    }

    private static DimensionMappingProfileDto[] NormalizeDimensions(string provider, IReadOnlyList<DimensionMappingProfileDto>? dimensions)
    {
        if (dimensions is null || dimensions.Count > 1000)
            throw new ArgumentException("Provide the dimension rules for this mapping.");
        var ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var result = new List<DimensionMappingProfileDto>();
        foreach (var row in dimensions)
        {
            if (row is null || !ids.Add(Text(row.ProfileId, "dimension rule ID")) || row.MeridianDimensions is null
                || row.ExternalDimensions?.ExternalGlDimensions is not { Count: > 0 and <= 30 } targets
                || targets.Any(pair => string.IsNullOrWhiteSpace(pair.Key) || string.IsNullOrWhiteSpace(pair.Value)))
                throw new ArgumentException("Each dimension rule requires one unique ID, source and provider dimensions.");
            result.Add(new(row.ProfileId, Text(row.DisplayName, "dimension rule name"), provider,
                AccountingSystemIntegrationService.CanonicalPostingDimensions(row.MeridianDimensions),
                new LedgerDimensionSetDto(ExternalGlDimensions: new SortedDictionary<string, string>(targets.ToDictionary(),
                    StringComparer.OrdinalIgnoreCase))));
        }
        return result.OrderBy(row => row.ProfileId, StringComparer.Ordinal).ToArray();
    }
}
