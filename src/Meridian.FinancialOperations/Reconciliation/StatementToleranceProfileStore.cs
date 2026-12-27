using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Meridian.Contracts.Integrity;
using Meridian.Contracts.Reconciliation;
using Meridian.Core.IO;
using Meridian.Storage.Archival;

namespace Meridian.FinancialOperations.Reconciliation;

/// <summary>A tolerance profile request the store refuses; <see cref="Code"/> is stable for clients.</summary>
public sealed class StatementToleranceProfileException(string code, string message) : InvalidOperationException(message)
{
    public string Code { get; } = code;
}

/// <summary>
/// Host-scoped, versioned statement reconciliation tolerance profiles. This is the governed replacement
/// for hand-editing <c>reconciliation/tolerance-profiles.json</c>:
/// <list type="bullet">
/// <item>Every change adds an immutable version with a reason and an audit entry, so the profile id and
/// version a statement run records always mean the same thresholds.</item>
/// <item>Statement matching resolves profiles through this store, so a saved version applies to the next
/// run without a restart.</item>
/// <item>On first use the old file's profiles are imported at their declared versions, and anything that
/// could not be carried over is reported as a compatibility note instead of being dropped silently.</item>
/// </list>
/// </summary>
public sealed partial class StatementToleranceProfileStore : IStatementToleranceProfileProvider
{
    public const int CurrentSchemaVersion = 1;
    public const string StoreRelativePath = "reconciliation/tolerance-profile-store.json";
    public const int MaxRulesPerCategory = 20;
    public const decimal MaxSettlementDays = 31m;
    public const decimal MaxBasisPoints = 10_000m;
    public const int MaxCandidateDateWindowDays = 31;
    private const int MaxRuleIdLength = 64;
    private const int MaxReasonLength = 500;

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web) { WriteIndented = true };
    private readonly string _storePath;
    private readonly string _legacyPath;
    private readonly Func<DateTimeOffset> _clock;
    private readonly SemaphoreSlim _gate = new(1, 1);

    public StatementToleranceProfileStore(string dataRoot, Func<DateTimeOffset>? clock = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(dataRoot);
        var guard = new RootedPathGuard(dataRoot);
        _storePath = guard.ResolvePath("reconciliation", "tolerance-profile-store.json");
        _legacyPath = guard.ResolvePath("reconciliation", "tolerance-profiles.json");
        _clock = clock ?? (() => DateTimeOffset.UtcNow);
    }

    public async Task<StatementToleranceProfileCatalogDto> GetCatalogAsync(CancellationToken ct = default)
    {
        var (state, notes) = await ReadLockedAsync(ct).ConfigureAwait(false);
        return Project(state, notes, Today());
    }

    /// <summary>One version of a profile, as a retained run recorded it; null when it is not kept here.</summary>
    public async Task<StatementToleranceProfileVersionDto?> GetVersionAsync(string profileId, int version, CancellationToken ct = default)
    {
        var (state, _) = await ReadLockedAsync(ct).ConfigureAwait(false);
        return TryFind(state, profileId)?.Versions.FirstOrDefault(candidate => candidate.Version == version);
    }

    /// <inheritdoc />
    /// <remarks>Resolves the version in force today. An unknown id throws <see cref="KeyNotFoundException"/> so the
    /// statement workflow fails closed instead of applying other thresholds under the requested id.</remarks>
    public ValueTask<StatementToleranceProfile> GetProfileAsync(string profileId, CancellationToken ct = default)
        => GetProfileAsync(profileId, DateOnly.FromDateTime(_clock().UtcDateTime), ct);

    /// <inheritdoc />
    /// <remarks>
    /// The newest version whose <see cref="StatementToleranceProfileVersionDto.EffectiveFrom"/> is on or before
    /// <paramref name="periodEnd"/>; a version without one applies to every period. A pending loosening never applies.
    /// </remarks>
    public async ValueTask<StatementToleranceProfile> GetProfileAsync(string profileId, DateOnly periodEnd, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(profileId);
        var (state, _) = await ReadLockedAsync(ct).ConfigureAwait(false);
        var profile = TryFind(state, profileId)
            ?? throw new KeyNotFoundException($"Statement tolerance profile '{profileId.Trim()}' was not registered.");
        return ToProfile(profile.ProfileId, VersionInForce(profile, periodEnd));
    }

    private static StatementToleranceProfileVersionDto VersionInForce(StoredProfile profile, DateOnly periodEnd)
    {
        for (var index = profile.Versions.Count - 1; index > 0; index--)
        {
            if (profile.Versions[index].EffectiveFrom is not { } from || from <= periodEnd)
                return profile.Versions[index];
        }

        return profile.Versions[0];
    }

    public Task<StatementToleranceProfileDto> CreateAsync(
        CreateStatementToleranceProfileRequest request, string actor, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        var profileId = RequireProfileId(request.ProfileId);
        var reason = RequireReason(request.Reason);
        var rules = RequireValidRules(request.Rules);
        return MutateAsync(actor, state =>
        {
            if (TryFind(state, profileId) is not null)
                throw new StatementToleranceProfileException("duplicate_profile", $"A tolerance profile named '{profileId}' already exists.");
            var now = _clock();
            var profile = new StoredProfile(profileId, IsBuiltIn: false,
                [new StatementToleranceProfileVersionDto(1, rules, actor, now, reason, StatementToleranceProfileOrigins.Edited)]);
            return (state with
            {
                Profiles = [.. state.Profiles, profile],
                Audit = [.. state.Audit, new StoredAudit(now, actor, "Created", profileId, 1, reason)]
            }, profileId);
        }, ct);
    }

    public Task<StatementToleranceProfileDto> ReviseAsync(
        string profileId, ReviseStatementToleranceProfileRequest request, string actor, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(profileId);
        ArgumentNullException.ThrowIfNull(request);
        var reason = RequireReason(request.Reason);
        var rules = RequireValidRules(request.Rules);
        return MutateAsync(actor, state =>
        {
            var profile = TryFind(state, profileId)
                ?? throw new StatementToleranceProfileException("unknown_profile", "Choose an existing tolerance profile.");
            var current = profile.Versions[^1];
            if (request.ExpectedVersion != current.Version)
                throw new StatementToleranceProfileException("stale_version",
                    $"This profile changed to version {current.Version}; reload before editing.");
            if (Compare(current.Rules, rules).Count == 0)
                throw new StatementToleranceProfileException("no_change", "These thresholds match the current version.");
            var changes = Compare(current.Rules, rules);
            if (changes.Any(IsLoosening) && !request.AcknowledgeLoosening)
                throw new StatementToleranceProfileException("loosening_not_acknowledged",
                    "This change widens what counts as a match. Review the preview and confirm the loosening to save it.");
            var now = _clock();
            if (changes.Any(IsLoosening))
            {
                // reconciliation-007: a loosening is a governed policy change. It waits for a second person
                // and changes no run until then.
                if (profile.Pending is { } waiting)
                    throw new StatementToleranceProfileException("pending_revision_exists",
                        $"Version {waiting.ProposedVersion}, proposed by {waiting.ProposedBy}, is waiting for approval. Approve or withdraw it first.");
                var pending = new StatementTolerancePendingRevisionDto(current.Version + 1, current.Version, rules, actor, now, reason, changes);
                return (state with
                {
                    Profiles = state.Profiles.Select(item => ReferenceEquals(item, profile) ? profile with { Pending = pending } : item).ToArray(),
                    Audit = [.. state.Audit, new StoredAudit(now, actor, "ProposedLoosening", profile.ProfileId, pending.ProposedVersion, reason)]
                }, profile.ProfileId);
            }
            // A tightening applies only where the version it narrows applies. Inheriting that version's
            // effective date keeps every earlier period on the version already in force for it, so a
            // one-person tightening of a loosening approved for a later date cannot reach earlier periods.
            var version = new StatementToleranceProfileVersionDto(current.Version + 1, rules, actor, now, reason, StatementToleranceProfileOrigins.Edited)
            {
                EffectiveFrom = current.EffectiveFrom
            };
            var updated = profile with { Versions = [.. profile.Versions, version] };
            return (state with
            {
                Profiles = state.Profiles.Select(item => ReferenceEquals(item, profile) ? updated : item).ToArray(),
                Audit = [.. state.Audit, new StoredAudit(now, actor, "Revised", profile.ProfileId, version.Version, reason)]
            }, profile.ProfileId);
        }, ct);
    }

    /// <summary>
    /// Saves a pending loosening as the next version. The approver must be someone other than its maker,
    /// the profile must not have changed since it was proposed, and it applies only to statement periods
    /// ending on or after its effective date. That defaults to the later of today and the date the current
    /// version starts. An earlier date reaches periods that have already ended, or brings a change approved
    /// for later forward, so it must be confirmed explicitly.
    /// </summary>
    public Task<StatementToleranceProfileDto> ApproveAsync(
        string profileId, ApproveStatementToleranceRevisionRequest request, string actor, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(profileId);
        ArgumentNullException.ThrowIfNull(request);
        var reason = RequireReason(request.Reason);
        return MutateAsync(actor, state =>
        {
            var profile = TryFind(state, profileId)
                ?? throw new StatementToleranceProfileException("unknown_profile", "Choose an existing tolerance profile.");
            var pending = RequirePending(profile, request.ProposedVersion, request.ProposalId);
            if (string.Equals(pending.ProposedBy.Trim(), actor.Trim(), StringComparison.OrdinalIgnoreCase))
                throw new StatementToleranceProfileException("self_approval",
                    "You proposed this loosening, so someone else must approve it.");
            var current = profile.Versions[^1];
            if (current.Version != pending.BaseVersion)
                throw new StatementToleranceProfileException("stale_pending_revision",
                    $"The profile changed to version {current.Version} after this loosening was proposed. Withdraw it and propose it again.");
            var now = _clock();
            var today = DateOnly.FromDateTime(now.UtcDateTime);
            var defaultFrom = DefaultEffectiveFrom(current, today);
            var effectiveFrom = request.EffectiveFrom ?? defaultFrom;
            if (effectiveFrom < defaultFrom && !request.AcknowledgeEarlierPeriods)
                throw RequiresEarlierPeriodConfirmation(profile, pending, effectiveFrom, defaultFrom, today);
            var version = new StatementToleranceProfileVersionDto(current.Version + 1, pending.Rules, pending.ProposedBy,
                pending.ProposedAtUtc, pending.Reason, StatementToleranceProfileOrigins.Edited)
            {
                ApprovedBy = actor,
                ApprovedAtUtc = now,
                EffectiveFrom = effectiveFrom
            };
            var updated = profile with { Versions = [.. profile.Versions, version], Pending = null };
            return (state with
            {
                Profiles = state.Profiles.Select(item => ReferenceEquals(item, profile) ? updated : item).ToArray(),
                Audit = [.. state.Audit, new StoredAudit(now, actor, "ApprovedLoosening", profile.ProfileId, version.Version,
                    string.Create(CultureInfo.InvariantCulture,
                        $"{reason} Effective for statement periods ending on or after {effectiveFrom:yyyy-MM-dd}{(effectiveFrom < today ? ", confirmed to reach periods that had already ended" : string.Empty)}{(current.EffectiveFrom > effectiveFrom ? string.Create(CultureInfo.InvariantCulture, $", confirmed to start before version {current.Version}, which applies from {current.EffectiveFrom:yyyy-MM-dd}") : string.Empty)}."))]
            }, profile.ProfileId);
        }, ct);
    }

    /// <summary>The effective date an approval gets when it names none: never before the version it builds on.</summary>
    private static DateOnly DefaultEffectiveFrom(StatementToleranceProfileVersionDto current, DateOnly today) =>
        current.EffectiveFrom is { } from && from > today ? from : today;

    /// <summary>Refuses an unconfirmed earlier date, stating every change it would make to the versions it replaces.</summary>
    private static StatementToleranceProfileException RequiresEarlierPeriodConfirmation(
        StoredProfile profile, StatementTolerancePendingRevisionDto pending, DateOnly effectiveFrom, DateOnly defaultFrom, DateOnly today)
    {
        var periods = InForcePeriods(profile, pending.Rules);
        var replaced = periods
            .Where((_, index) => index == periods.Count - 1 || periods[index + 1].From > effectiveFrom)
            .Select(static period => $"from version {period.Version}: {(period.Changes.Count == 0 ? "nothing" : string.Join("; ", period.Changes.Select(DescribeChange)))}");
        var reach = effectiveFrom < today
            ? "This date reaches statement periods that have already ended."
            : $"This date is before version {profile.Versions[^1].Version} starts, so it brings limits approved for later forward.";
        return new StatementToleranceProfileException(
            effectiveFrom < today ? "effective_date_in_past" : "effective_date_before_current_version",
            string.Create(CultureInfo.InvariantCulture,
                $"{reach} From {effectiveFrom:yyyy-MM-dd} the limits would change {string.Join(". They would also change ", replaced)}. Confirm that the loosening should apply from then, or choose {defaultFrom:yyyy-MM-dd} or a later date."));
    }

    private static string DescribeChange(StatementToleranceChangeDto change)
    {
        var subject = $"{change.Category} {change.RuleId} {change.Setting}";
        return change.Direction is "Added" or "Removed"
            ? $"{subject} {change.Direction.ToLowerInvariant()}"
            : $"{subject} {Value(change.Before)} to {Value(change.After)}";

        static string Value(decimal? value) => value?.ToString("0.##########", CultureInfo.InvariantCulture) ?? "unset";
    }

    /// <summary>Which version governs each span of statement period ends, and what <paramref name="proposed"/> would change there.</summary>
    private static List<StatementToleranceInForcePeriodDto> InForcePeriods(StoredProfile profile, StatementToleranceRulesDto proposed)
    {
        var starts = profile.Versions.Select(static version => version.EffectiveFrom)
            .Where(static from => from is not null).Distinct().Order();
        var periods = new List<StatementToleranceInForcePeriodDto>();
        foreach (var start in starts.Prepend(null))
        {
            var version = VersionInForce(profile, start ?? DateOnly.MinValue);
            if (periods.Count == 0 || periods[^1].Version != version.Version)
                periods.Add(new StatementToleranceInForcePeriodDto(version.Version, start, Compare(version.Rules, proposed)));
        }

        return periods;
    }

    /// <summary>Discards a pending loosening. Its maker or anyone else permitted to change profiles may withdraw it.</summary>
    public Task<StatementToleranceProfileDto> WithdrawAsync(
        string profileId, WithdrawStatementToleranceRevisionRequest request, string actor, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(profileId);
        ArgumentNullException.ThrowIfNull(request);
        var reason = RequireReason(request.Reason);
        return MutateAsync(actor, state =>
        {
            var profile = TryFind(state, profileId)
                ?? throw new StatementToleranceProfileException("unknown_profile", "Choose an existing tolerance profile.");
            var pending = RequirePending(profile, request.ProposedVersion, request.ProposalId);
            var now = _clock();
            return (state with
            {
                Profiles = state.Profiles.Select(item => ReferenceEquals(item, profile) ? profile with { Pending = null } : item).ToArray(),
                Audit = [.. state.Audit, new StoredAudit(now, actor, "WithdrewLoosening", profile.ProfileId, pending.ProposedVersion, reason)]
            }, profile.ProfileId);
        }, ct);
    }

    private static StatementTolerancePendingRevisionDto RequirePending(StoredProfile profile, int proposedVersion, string? proposalId)
    {
        if (profile.Pending is not { } pending)
            throw new StatementToleranceProfileException("no_pending_revision", "No loosening is waiting for approval on this profile.");
        if (pending.ProposedVersion != proposedVersion)
            throw new StatementToleranceProfileException("stale_pending_revision",
                $"The waiting loosening is version {pending.ProposedVersion}; reload before acting on it.");
        // A withdrawn proposal can be replaced by another with the same version number, so the number alone
        // does not say which thresholds the caller reviewed.
        if (!string.Equals(ProposalIdFor(profile.ProfileId, pending), proposalId, StringComparison.Ordinal))
            throw new StatementToleranceProfileException("stale_pending_revision",
                "The waiting loosening is not the one you reviewed. Reload, check its thresholds, then decide.");
        return pending;
    }

    private static string ProposalIdFor(string profileId, StatementTolerancePendingRevisionDto pending) =>
        Sha256Digest.ComputeUtf8(JsonSerializer.Serialize(
            new ProposalContent(profileId, pending with
            {
                ProposalId = null,
                InForceVersion = null,
                ChangesFromInForce = null,
                DefaultEffectiveFrom = null,
                InForcePeriods = null
            }), JsonOptions));

    private sealed record ProposalContent(string ProfileId, StatementTolerancePendingRevisionDto Revision);

    /// <summary>
    /// Compares proposed thresholds with the profile's current version (or with nothing for a new id) and
    /// says what saving would reach. Saves nothing.
    /// </summary>
    public async Task<StatementToleranceImpactPreviewDto> PreviewAsync(
        string profileId,
        StatementToleranceRulesDto? proposed,
        IReadOnlyList<StatementToleranceProfileUsage> schedules,
        IReadOnlyList<string?> retainedImportProfileIds,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(schedules);
        ArgumentNullException.ThrowIfNull(retainedImportProfileIds);
        var id = RequireProfileId(profileId);
        var problems = ValidateRules(proposed);
        var (state, _) = await ReadLockedAsync(ct).ConfigureAwait(false);
        var existing = TryFind(state, id);
        var current = existing?.Versions[^1];
        var changes = proposed is null || problems.Count > 0
            ? []
            : current is null ? Compare(null, Trim(proposed)) : Compare(current.Rules, Trim(proposed));
        var loosens = current is not null && changes.Any(IsLoosening);
        var isDefault = string.Equals(id, StatementToleranceProfile.DefaultProfileId, StringComparison.OrdinalIgnoreCase);

        var matchingSchedules = schedules
            .Where(schedule => string.Equals(schedule.ProfileId?.Trim(), id, StringComparison.OrdinalIgnoreCase))
            .ToArray();
        var retainedCount = retainedImportProfileIds.Count(candidate =>
            string.Equals(string.IsNullOrWhiteSpace(candidate) ? StatementToleranceProfile.DefaultProfileId : candidate.Trim(),
                id, StringComparison.OrdinalIgnoreCase));
        var proposedVersion = (current?.Version ?? 0) + 1;

        var consequences = new List<string>();
        if (current is null)
        {
            consequences.Add($"Saving creates '{id}' at version 1. Nothing uses it until a statement run or fetch schedule names it.");
            if (matchingSchedules.Length > 0)
                consequences.Add($"{Count(matchingSchedules.Length, "fetch schedule")} already name '{id}'. Their runs fail today because the profile does not exist; after saving they match with version 1.");
        }
        else
        {
            consequences.Add($"Saving adds version {proposedVersion}. Version {current.Version} and earlier stay unchanged.");
            consequences.Add(retainedCount == 0
                ? "No retained statement imports name this profile."
                : $"{Count(retainedCount, "retained statement import")} used this profile. Each keeps the version recorded on its run; its breaks and cases are not re-matched.");
            if (matchingSchedules.Length > 0)
            {
                var enabled = matchingSchedules.Count(static schedule => schedule.Enabled);
                consequences.Add($"{Count(matchingSchedules.Length, "fetch schedule")} use this profile ({enabled} enabled). Their next runs match with version {proposedVersion}.");
            }
            if (isDefault)
                consequences.Add("Statement runs that name no profile use this one, so they also match with the new version.");
            if (loosens)
                consequences.Add($"This widens what counts as a match. Differences that are breaks under version {current.Version} can be matched within tolerance on later runs. Saving requires confirming the loosening, and the new version then waits for someone else to approve it. It applies only to statement periods ending on or after the approved effective date.");
            else if (changes.Count > 0)
                consequences.Add($"This only narrows what counts as a match. Later runs can raise breaks that version {current.Version} would have matched within tolerance.");
        }

        var notEstablished = new List<string>
        {
            "Which future statement rows change outcome: that depends on statements not yet received.",
            "Whether retained breaks would match under the proposed thresholds: retained runs are not re-matched.",
            "Manual statement runs that will name this profile: they are chosen when each run is started."
        };

        return new StatementToleranceImpactPreviewDto(
            id,
            current is null,
            current?.Version,
            proposedVersion,
            changes,
            loosens,
            problems,
            retainedCount,
            matchingSchedules.Select(static schedule => schedule.UsageId).OrderBy(static value => value, StringComparer.Ordinal).ToArray(),
            consequences,
            notEstablished);
    }

    /// <summary>Audit entries, newest first.</summary>
    public async Task<IReadOnlyList<(DateTimeOffset AtUtc, string Actor, string Action, string ProfileId, int Version, string Reason)>> GetAuditAsync(
        CancellationToken ct = default)
    {
        var (state, _) = await ReadLockedAsync(ct).ConfigureAwait(false);
        return state.Audit.Reverse()
            .Select(static entry => (entry.AtUtc, entry.Actor, entry.Action, entry.ProfileId, entry.Version, entry.Reason))
            .ToArray();
    }

    /// <summary>Problems that stop these thresholds from being saved as a new version; empty when valid.</summary>
    public static IReadOnlyList<string> ValidateRules(StatementToleranceRulesDto? rules)
    {
        var problems = new List<string>();
        if (rules is null)
        {
            problems.Add("Provide cash, position and transaction rules.");
            return problems;
        }

        CheckCategory("Cash", rules.CashRules, rule => rule.RuleId, problems, rule =>
        {
            NonNegative(problems, "Cash", rule.RuleId, "absolute tolerance", rule.AbsoluteCashTolerance);
            if (rule.BasisPointCashTolerance is { } bps)
            {
                NonNegative(problems, "Cash", rule.RuleId, "basis-point tolerance", bps);
                if (bps > MaxBasisPoints)
                    problems.Add($"Cash rule '{rule.RuleId}': the basis-point tolerance can be at most {MaxBasisPoints:0} (100% of the expected amount).");
            }
            SettlementDays(problems, "Cash", rule.RuleId, rule.SettlementDateToleranceDays);
        });
        CheckCategory("Position", rules.PositionRules, rule => rule.RuleId, problems, rule =>
        {
            NonNegative(problems, "Position", rule.RuleId, "quantity tolerance", rule.QuantityTolerance);
            NonNegative(problems, "Position", rule.RuleId, "market value tolerance", rule.MarketValueTolerance);
            NonNegative(problems, "Position", rule.RuleId, "price tolerance", rule.PriceTolerance);
            if (rule.BasisPointMarketValueTolerance is { } bps)
            {
                NonNegative(problems, "Position", rule.RuleId, "basis-point market value tolerance", bps);
                if (bps > MaxBasisPoints)
                    problems.Add($"Position rule '{rule.RuleId}': the basis-point market value tolerance can be at most {MaxBasisPoints:0} (100% of the expected value).");
            }
        });
        CheckCategory("Transaction", rules.TransactionRules, rule => rule.RuleId, problems, rule =>
        {
            NonNegative(problems, "Transaction", rule.RuleId, "amount tolerance", rule.AbsoluteCashTolerance);
            NonNegative(problems, "Transaction", rule.RuleId, "price tolerance", rule.PriceTolerance);
            SettlementDays(problems, "Transaction", rule.RuleId, rule.SettlementDateToleranceDays);
        });
        if (rules.CandidateDateWindowDays is { } window && (window < 0 || window > MaxCandidateDateWindowDays))
            problems.Add($"The candidate window must be between 0 and {MaxCandidateDateWindowDays} business days.");
        if (rules.AbsorbedVarianceCap is < 0m)
            problems.Add("The limit on differences accepted inside tolerance cannot be negative.");
        return problems;
    }

    /// <summary>Field-by-field differences. A missing <paramref name="before"/> lists every rule as added.</summary>
    public static IReadOnlyList<StatementToleranceChangeDto> Compare(StatementToleranceRulesDto? before, StatementToleranceRulesDto after)
    {
        ArgumentNullException.ThrowIfNull(after);
        var changes = new List<StatementToleranceChangeDto>();
        CompareCategory(changes, "Cash", before?.CashRules ?? [], after.CashRules, static rule => rule.RuleId, static rule =>
        [
            ("absoluteCashTolerance", "base currency", rule.AbsoluteCashTolerance),
            ("basisPointCashTolerance", "bps of expected amount", rule.BasisPointCashTolerance),
            ("settlementDateToleranceDays", "days", rule.SettlementDateToleranceDays)
        ]);
        CompareCategory(changes, "Position", before?.PositionRules ?? [], after.PositionRules, static rule => rule.RuleId, static rule =>
        [
            ("quantityTolerance", "units", rule.QuantityTolerance),
            ("marketValueTolerance", "base currency", rule.MarketValueTolerance),
            ("basisPointMarketValueTolerance", "bps of expected value", rule.BasisPointMarketValueTolerance),
            ("priceTolerance", "per unit", rule.PriceTolerance)
        ]);
        CompareCategory(changes, "Transaction", before?.TransactionRules ?? [], after.TransactionRules, static rule => rule.RuleId, static rule =>
        [
            ("absoluteCashTolerance", "base currency", rule.AbsoluteCashTolerance),
            ("settlementDateToleranceDays", "days", rule.SettlementDateToleranceDays),
            ("priceTolerance", "per unit", rule.PriceTolerance)
        ]);
        CompareMatchingSettings(changes, before, after);
        return changes;
    }

    /// <summary>
    /// Profile-wide settings. A wider candidate window offers more pairs for review; a higher or removed
    /// limit on differences accepted inside tolerance lets more through without review. Both are loosenings.
    /// </summary>
    private static void CompareMatchingSettings(
        List<StatementToleranceChangeDto> changes, StatementToleranceRulesDto? before, StatementToleranceRulesDto after)
    {
        if (before is null)
            return;

        var oldWindow = before.CandidateDateWindowDays ?? StatementToleranceProfile.DefaultCandidateDateWindowDays;
        var newWindow = after.CandidateDateWindowDays ?? StatementToleranceProfile.DefaultCandidateDateWindowDays;
        if (oldWindow != newWindow)
            changes.Add(new StatementToleranceChangeDto("Matching", "profile", "candidateDateWindowDays", "business days",
                oldWindow, newWindow, newWindow > oldWindow ? "Looser" : "Tighter"));

        if (before.AbsorbedVarianceCap != after.AbsorbedVarianceCap)
        {
            // No limit is the loosest setting, so removing one loosens and adding one tightens.
            var looser = after.AbsorbedVarianceCap is not { } next
                || (before.AbsorbedVarianceCap is { } previous && next > previous);
            changes.Add(new StatementToleranceChangeDto("Matching", "profile", "absorbedVarianceCap", "base currency",
                before.AbsorbedVarianceCap, after.AbsorbedVarianceCap, looser ? "Looser" : "Tighter"));
        }
    }

    public static bool IsLoosening(StatementToleranceChangeDto change) =>
        change.Direction is "Looser" or "Added";

    /// <summary>The thresholds a statement run applies for one stored version.</summary>
    public static StatementToleranceProfile ToProfile(string profileId, StatementToleranceProfileVersionDto version) => new(
        profileId,
        version.Version,
        version.Rules.CashRules.Select(static rule => new CashToleranceRule(
            rule.RuleId, rule.AbsoluteCashTolerance, rule.BasisPointCashTolerance, Days(rule.SettlementDateToleranceDays))).ToArray(),
        version.Rules.PositionRules.Select(static rule => new PositionToleranceRule(
            rule.RuleId, rule.QuantityTolerance, rule.MarketValueTolerance, rule.PriceTolerance)
        {
            BasisPointMarketValueTolerance = rule.BasisPointMarketValueTolerance
        }).ToArray(),
        version.Rules.TransactionRules.Select(static rule => new TransactionToleranceRule(
            rule.RuleId, rule.AbsoluteCashTolerance, Days(rule.SettlementDateToleranceDays), rule.PriceTolerance)).ToArray())
    {
        CandidateDateWindowDays = version.Rules.CandidateDateWindowDays ?? StatementToleranceProfile.DefaultCandidateDateWindowDays,
        AbsorbedVarianceCap = version.Rules.AbsorbedVarianceCap
    };

    public static StatementToleranceRulesDto ToRules(StatementToleranceProfile profile) => new(
        profile.CashRules.Select(static rule => new StatementCashToleranceRuleDto(
            rule.RuleId, rule.AbsoluteCashTolerance, rule.BasisPointCashTolerance, ToDays(rule.SettlementDateTolerance))).ToArray(),
        profile.PositionRules.Select(static rule => new StatementPositionToleranceRuleDto(
            rule.RuleId, rule.QuantityTolerance, rule.MarketValueTolerance, rule.PriceTolerance)
        {
            BasisPointMarketValueTolerance = rule.BasisPointMarketValueTolerance
        }).ToArray(),
        profile.TransactionRules.Select(static rule => new StatementTransactionToleranceRuleDto(
            rule.RuleId, rule.AbsoluteCashTolerance, ToDays(rule.SettlementDateTolerance), rule.PriceTolerance)).ToArray())
    {
        CandidateDateWindowDays = profile.CandidateDateWindowDays == StatementToleranceProfile.DefaultCandidateDateWindowDays
            ? null
            : profile.CandidateDateWindowDays,
        AbsorbedVarianceCap = profile.AbsorbedVarianceCap
    };

    private async Task<StatementToleranceProfileDto> MutateAsync(
        string actor, Func<StoredState, (StoredState State, string ProfileId)> change, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(actor))
            throw new StatementToleranceProfileException("actor_required", "An authenticated actor is required to change tolerance profiles.");
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var (state, notes) = await LoadAsync(ct).ConfigureAwait(false);
            var (next, profileId) = change(state);
            next = next with { SchemaVersion = CurrentSchemaVersion };
            await AtomicFileWriter.WriteAsync(_storePath, JsonSerializer.Serialize(next, JsonOptions), ct).ConfigureAwait(false);
            return Project(next, notes, Today()).Profiles.Single(profile => profile.ProfileId == profileId);
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task<(StoredState State, IReadOnlyList<string> Notes)> ReadLockedAsync(CancellationToken ct)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            return await LoadAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task<(StoredState State, IReadOnlyList<string> Notes)> LoadAsync(CancellationToken ct)
    {
        var legacyHash = File.Exists(_legacyPath)
            ? Sha256Digest.Compute(await File.ReadAllBytesAsync(_legacyPath, ct).ConfigureAwait(false))
            : null;
        if (!File.Exists(_storePath))
            return SeedFromLegacy(legacyHash);

        StoredState? state;
        try
        {
            await using var stream = File.OpenRead(_storePath);
            state = await JsonSerializer.DeserializeAsync<StoredState>(stream, JsonOptions, ct).ConfigureAwait(false);
        }
        catch (JsonException ex)
        {
            throw new StatementToleranceProfileException("store_unreadable",
                $"The tolerance profile store ({StoreRelativePath}) could not be read: {ex.Message} It has been left as it is.");
        }

        if (state is null || state.Profiles is null || state.Profiles.Count == 0)
            throw new StatementToleranceProfileException("store_unreadable",
                $"The tolerance profile store ({StoreRelativePath}) has no profiles. It has been left as it is.");
        if (state.SchemaVersion > CurrentSchemaVersion)
            throw new StatementToleranceProfileException("unsupported_schema",
                $"The tolerance profile store was written by a newer Meridian (schema {state.SchemaVersion}; this host reads up to {CurrentSchemaVersion}). It has been left as it is.");

        var notes = new List<string>(state.LegacyImport?.Notes ?? []);
        if (state.Extra is { Count: > 0 } extra)
            notes.Add($"The tolerance profile store has fields this host does not recognize ({string.Join(", ", extra.Keys.Order(StringComparer.Ordinal))}). They are kept when the store is saved.");
        if (legacyHash is not null && !string.Equals(legacyHash, state.LegacyImport?.SourceHash, StringComparison.Ordinal))
            notes.Add($"{FileStatementToleranceProfileProvider.RelativePath} changed after tolerance profiles moved to the governed store. Edits to that file no longer apply; make them as a new profile version instead.");
        return (state, notes);
    }

    private (StoredState State, IReadOnlyList<string> Notes) SeedFromLegacy(string? legacyHash)
    {
        var builtIn = new StoredProfile(StatementToleranceProfile.DefaultProfileId, IsBuiltIn: true,
        [
            new StatementToleranceProfileVersionDto(StatementToleranceProfile.DefaultProfileVersion,
                ToRules(StatementToleranceProfile.Default), "system", DateTimeOffset.UnixEpoch,
                "Built-in statement matching thresholds.", StatementToleranceProfileOrigins.BuiltIn)
        ]);
        if (legacyHash is null)
            return (new StoredState(CurrentSchemaVersion, [builtIn], [], null), []);

        var notes = new List<string>();
        var profiles = new List<StoredProfile> { builtIn };
        LegacyFile? document = null;
        try
        {
            document = JsonSerializer.Deserialize<LegacyFile>(File.ReadAllText(_legacyPath), JsonOptions);
        }
        catch (JsonException ex)
        {
            notes.Add($"{FileStatementToleranceProfileProvider.RelativePath} could not be read ({ex.Message}). None of its profiles were imported; it was also ignored before this version.");
        }

        // Until the store is first saved the import is recomputed on each read; dating it by the file keeps it stable.
        var importedAt = new DateTimeOffset(File.GetLastWriteTimeUtc(_legacyPath), TimeSpan.Zero);
        var entries = (document?.Profiles ?? []).ToArray();
        if (entries.Any(static entry => entry is null || string.IsNullOrWhiteSpace(entry.ProfileId)))
            notes.Add($"{FileStatementToleranceProfileProvider.RelativePath} has profile entries without a profile id. They were never applied and were not imported.");
        if (document?.Extra is { Count: > 0 } fileExtra)
            notes.Add($"{FileStatementToleranceProfileProvider.RelativePath} has settings this host does not recognize ({string.Join(", ", fileExtra.Keys.Order(StringComparer.Ordinal))}). They were never applied and were not imported.");

        foreach (var group in entries
                     .Where(static entry => entry is not null && !string.IsNullOrWhiteSpace(entry.ProfileId))
                     .Select(static entry => entry!)
                     .GroupBy(static entry => entry.ProfileId.Trim(), StringComparer.OrdinalIgnoreCase))
        {
            var ordered = group.OrderByDescending(static entry => entry.Version).ToArray();
            var entry = ordered[0];
            var profileId = group.Key;
            var version = entry.Version <= 0 ? 1 : entry.Version;
            if (ordered.Length > 1)
                notes.Add($"{FileStatementToleranceProfileProvider.RelativePath} lists '{profileId}' {ordered.Length} times. Only version {version}, the one matching applied, was imported.");
            if (entry.Extra is { Count: > 0 } entryExtra)
                notes.Add($"Profile '{profileId}' in {FileStatementToleranceProfileProvider.RelativePath} has settings this host does not recognize ({string.Join(", ", entryExtra.Keys.Order(StringComparer.Ordinal))}). They were never applied and were not imported.");

            var rules = MapLegacy(entry);
            var problems = ValidateRules(rules);
            if (problems.Count > 0)
                notes.Add($"Profile '{profileId}' was imported as it was applied, but a new version would be refused: {string.Join(" ", problems)} Matching treats negative thresholds as their absolute value; revise the profile to correct them.");

            var imported = new StatementToleranceProfileVersionDto(version, rules, "legacy-file", importedAt,
                $"Imported from {FileStatementToleranceProfileProvider.RelativePath}.", StatementToleranceProfileOrigins.ImportedFromLegacyFile);
            notes.Add($"Imported '{profileId}' version {version} from {FileStatementToleranceProfileProvider.RelativePath}. Runs that recorded version {version} keep meaning these thresholds unless that file was edited without changing the version; earlier versions were not kept by the file and cannot be shown.");

            var builtInIndex = profiles.FindIndex(profile =>
                string.Equals(profile.ProfileId, profileId, StringComparison.OrdinalIgnoreCase));
            if (builtInIndex >= 0)
            {
                // The old provider kept the highest version per id, with the operator's entry winning a tie,
                // so an imported default at version 1 replaces the built-in thresholds it overrode.
                var seed = profiles[builtInIndex];
                profiles[builtInIndex] = seed with
                {
                    Versions = version <= seed.Versions[^1].Version
                        ? [imported with { Version = seed.Versions[^1].Version }]
                        : [.. seed.Versions, imported]
                };
            }
            else
            {
                profiles.Add(new StoredProfile(profileId, IsBuiltIn: false, [imported]));
            }
        }

        return (new StoredState(CurrentSchemaVersion, profiles, [], new StoredLegacyImport(legacyHash, importedAt, notes)), notes);
    }

    private static StatementToleranceRulesDto MapLegacy(LegacyProfile profile) => new(
        (profile.CashRules ?? []).Where(static rule => rule is not null).Select(static rule => new StatementCashToleranceRuleDto(
            rule!.RuleId ?? string.Empty, rule.AbsoluteCashTolerance, rule.BasisPointCashTolerance, CanonicalDays((decimal)rule.SettlementDateToleranceDays))).ToArray(),
        (profile.PositionRules ?? []).Where(static rule => rule is not null).Select(static rule => new StatementPositionToleranceRuleDto(
            rule!.RuleId ?? string.Empty, rule.QuantityTolerance, rule.MarketValueTolerance, rule.PriceTolerance)).ToArray(),
        (profile.TransactionRules ?? []).Where(static rule => rule is not null).Select(static rule => new StatementTransactionToleranceRuleDto(
            rule!.RuleId ?? string.Empty, rule.AbsoluteCashTolerance, CanonicalDays((decimal)rule.SettlementDateToleranceDays), rule.PriceTolerance)).ToArray());

    private DateOnly Today() => DateOnly.FromDateTime(_clock().UtcDateTime);

    /// <summary>
    /// The pending loosening as a reader sees it: its proposal id and, when the version in force today is not
    /// the one it was proposed against, the change from that version. It also states the effective date an
    /// approval gets by default and the change from each version an earlier date would replace. The approver
    /// then sees what those limits would become, not only the change from the newest version.
    /// </summary>
    private static StatementTolerancePendingRevisionDto? ProjectPending(StoredProfile profile, DateOnly today)
    {
        if (profile.Pending is not { } pending)
            return null;
        var projected = pending with
        {
            ProposalId = ProposalIdFor(profile.ProfileId, pending),
            DefaultEffectiveFrom = DefaultEffectiveFrom(profile.Versions[^1], today),
            InForcePeriods = InForcePeriods(profile, pending.Rules)
        };
        var inForce = VersionInForce(profile, today);
        return inForce.Version == pending.BaseVersion
            ? projected
            : projected with { InForceVersion = inForce.Version, ChangesFromInForce = Compare(inForce.Rules, pending.Rules) };
    }

    private static StatementToleranceProfileCatalogDto Project(StoredState state, IReadOnlyList<string> notes, DateOnly today) => new(
        CurrentSchemaVersion,
        StatementToleranceProfile.DefaultProfileId,
        state.Profiles
            .OrderByDescending(static profile => profile.IsBuiltIn)
            .ThenBy(static profile => profile.ProfileId, StringComparer.OrdinalIgnoreCase)
            .Select(profile => new StatementToleranceProfileDto(
                profile.ProfileId,
                profile.IsBuiltIn,
                profile.Versions[^1],
                profile.Versions.Reverse().ToArray())
            {
                Pending = ProjectPending(profile, today)
            })
            .ToArray(),
        notes);

    private static StoredProfile? TryFind(StoredState state, string? profileId) =>
        state.Profiles.FirstOrDefault(profile =>
            string.Equals(profile.ProfileId, profileId?.Trim(), StringComparison.OrdinalIgnoreCase));

    private static StatementToleranceRulesDto RequireValidRules(StatementToleranceRulesDto? rules)
    {
        var problems = ValidateRules(rules);
        if (problems.Count > 0)
            throw new StatementToleranceProfileException("invalid_rules", string.Join(" ", problems));
        return Trim(rules!);
    }

    /// <summary>Trims rule ids and puts settlement windows on the millisecond grid matching applies.</summary>
    private static StatementToleranceRulesDto Trim(StatementToleranceRulesDto rules) => new(
        (rules.CashRules ?? []).Select(static rule => rule with
        {
            RuleId = rule.RuleId?.Trim() ?? string.Empty,
            SettlementDateToleranceDays = CanonicalDays(rule.SettlementDateToleranceDays)
        }).ToArray(),
        (rules.PositionRules ?? []).Select(static rule => rule with { RuleId = rule.RuleId?.Trim() ?? string.Empty }).ToArray(),
        (rules.TransactionRules ?? []).Select(static rule => rule with
        {
            RuleId = rule.RuleId?.Trim() ?? string.Empty,
            SettlementDateToleranceDays = CanonicalDays(rule.SettlementDateToleranceDays)
        }).ToArray())
    {
        CandidateDateWindowDays = rules.CandidateDateWindowDays,
        AbsorbedVarianceCap = rules.AbsorbedVarianceCap
    };

    private static string RequireProfileId(string? profileId)
    {
        var trimmed = profileId?.Trim().ToLowerInvariant() ?? string.Empty;
        if (!ProfileIdPattern().IsMatch(trimmed))
            throw new StatementToleranceProfileException("invalid_profile_id",
                "Use 3 to 64 lowercase letters, digits and hyphens for the profile id, starting and ending with a letter or digit.");
        return trimmed;
    }

    private static string RequireReason(string? reason)
    {
        var trimmed = reason?.Trim() ?? string.Empty;
        if (trimmed.Length == 0)
            throw new StatementToleranceProfileException("reason_required", "Say why this change is being made.");
        if (trimmed.Length > MaxReasonLength)
            throw new StatementToleranceProfileException("reason_too_long", $"Keep the reason to {MaxReasonLength} characters.");
        return trimmed;
    }

    private static void CheckCategory<T>(
        string category, IReadOnlyList<T>? rules, Func<T, string?> ruleId, List<string> problems, Action<T> checkRule)
        where T : class
    {
        if (rules is null || rules.Count == 0)
        {
            problems.Add($"Add at least one {category.ToLowerInvariant()} rule; without one, {category.ToLowerInvariant()} rows are never matched.");
            return;
        }

        if (rules.Count > MaxRulesPerCategory)
            problems.Add($"Keep {category.ToLowerInvariant()} rules to {MaxRulesPerCategory}.");
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var rule in rules)
        {
            if (rule is null)
            {
                problems.Add($"{category} rules cannot contain an empty entry.");
                continue;
            }

            var id = ruleId(rule)?.Trim() ?? string.Empty;
            if (id.Length == 0)
                problems.Add($"Give every {category.ToLowerInvariant()} rule an id.");
            else if (id.Length > MaxRuleIdLength)
                problems.Add($"{category} rule id '{id[..16]}…' is longer than {MaxRuleIdLength} characters.");
            else if (!seen.Add(id))
                problems.Add($"{category} rule id '{id}' is used twice.");
            checkRule(rule);
        }
    }

    private static void NonNegative(List<string> problems, string category, string? ruleId, string label, decimal value)
    {
        if (value < 0)
            problems.Add($"{category} rule '{ruleId}': the {label} cannot be negative.");
    }

    private static void SettlementDays(List<string> problems, string category, string? ruleId, decimal days)
    {
        if (days < 0)
            problems.Add($"{category} rule '{ruleId}': the settlement window cannot be negative.");
        else if (days > MaxSettlementDays)
            problems.Add($"{category} rule '{ruleId}': the settlement window can be at most {MaxSettlementDays:0} days.");
    }

    private static void CompareCategory<T>(
        List<StatementToleranceChangeDto> changes,
        string category,
        IReadOnlyList<T> before,
        IReadOnlyList<T> after,
        Func<T, string> ruleId,
        Func<T, (string Setting, string Unit, decimal? Value)[]> settings)
    {
        var beforeById = before.GroupBy(rule => ruleId(rule).Trim(), StringComparer.Ordinal)
            .ToDictionary(static group => group.Key, static group => group.First(), StringComparer.Ordinal);
        var afterIds = new HashSet<string>(StringComparer.Ordinal);
        foreach (var rule in after)
        {
            var id = ruleId(rule).Trim();
            afterIds.Add(id);
            if (!beforeById.TryGetValue(id, out var previous))
            {
                changes.Add(new StatementToleranceChangeDto(category, id, "rule", string.Empty, null, null, "Added"));
                continue;
            }

            var oldSettings = settings(previous);
            var newSettings = settings(rule);
            for (var index = 0; index < newSettings.Length; index++)
            {
                var (setting, unit, value) = newSettings[index];
                var old = oldSettings[index].Value;
                if (old == value)
                    continue;
                // A missing optional allowance contributes nothing, so null compares as zero.
                var direction = (value ?? 0m) > (old ?? 0m) ? "Looser" : "Tighter";
                changes.Add(new StatementToleranceChangeDto(category, id, setting, unit, old, value, direction));
            }
        }

        foreach (var removed in beforeById.Keys.Where(id => !afterIds.Contains(id)).Order(StringComparer.Ordinal))
            changes.Add(new StatementToleranceChangeDto(category, removed, "rule", string.Empty, null, null, "Removed"));
    }

    // Settlement windows are stored as decimal days and applied to the millisecond, so a window such as
    // the built-in five minutes round-trips exactly and its run fingerprint does not change.
    private static TimeSpan Days(decimal days) =>
        TimeSpan.FromMilliseconds((double)Math.Round(days * 86_400_000m, MidpointRounding.AwayFromZero));

    private static decimal ToDays(TimeSpan window) => CanonicalDays((decimal)window.Ticks / TimeSpan.TicksPerDay);

    private static decimal CanonicalDays(decimal days) =>
        Math.Round(days * 86_400_000m, MidpointRounding.AwayFromZero) / 86_400_000m;

    private static string Count(int count, string noun) =>
        count.ToString(CultureInfo.InvariantCulture) + " " + (count == 1 ? noun : noun + "s");

    [GeneratedRegex("^[a-z0-9][a-z0-9-]{1,62}[a-z0-9]$", RegexOptions.CultureInvariant)]
    private static partial Regex ProfileIdPattern();

    private sealed record StoredState(
        int SchemaVersion,
        IReadOnlyList<StoredProfile> Profiles,
        IReadOnlyList<StoredAudit> Audit,
        StoredLegacyImport? LegacyImport)
    {
        [JsonExtensionData]
        public Dictionary<string, JsonElement>? Extra { get; init; }
    }

    private sealed record StoredProfile(
        string ProfileId,
        bool IsBuiltIn,
        IReadOnlyList<StatementToleranceProfileVersionDto> Versions)
    {
        /// <summary>A loosening waiting for a second person. Absent in stores written before reconciliation-007.</summary>
        public StatementTolerancePendingRevisionDto? Pending { get; init; }
    }

    private sealed record StoredAudit(
        DateTimeOffset AtUtc,
        string Actor,
        string Action,
        string ProfileId,
        int Version,
        string Reason);

    private sealed record StoredLegacyImport(
        string SourceHash,
        DateTimeOffset ImportedAtUtc,
        IReadOnlyList<string> Notes);

    private sealed record LegacyFile(IReadOnlyList<LegacyProfile?>? Profiles)
    {
        [JsonExtensionData]
        public Dictionary<string, JsonElement>? Extra { get; init; }
    }

    private sealed record LegacyProfile(
        string ProfileId,
        int Version,
        IReadOnlyList<LegacyCashRule?>? CashRules,
        IReadOnlyList<LegacyPositionRule?>? PositionRules,
        IReadOnlyList<LegacyTransactionRule?>? TransactionRules)
    {
        [JsonExtensionData]
        public Dictionary<string, JsonElement>? Extra { get; init; }
    }

    private sealed record LegacyCashRule(string? RuleId, decimal AbsoluteCashTolerance, decimal? BasisPointCashTolerance, double SettlementDateToleranceDays);

    private sealed record LegacyPositionRule(string? RuleId, decimal QuantityTolerance, decimal MarketValueTolerance, decimal PriceTolerance);

    private sealed record LegacyTransactionRule(string? RuleId, decimal AbsoluteCashTolerance, double SettlementDateToleranceDays, decimal PriceTolerance);
}

/// <summary>Something that names a tolerance profile, for impact previews (a fetch schedule today).</summary>
public sealed record StatementToleranceProfileUsage(string UsageId, string? ProfileId, bool Enabled);
