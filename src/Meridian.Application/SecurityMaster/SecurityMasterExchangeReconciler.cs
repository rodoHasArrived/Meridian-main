using System.Text.Json;
using Meridian.Contracts.SecurityMaster;
using Meridian.Storage.SecurityMaster;

namespace Meridian.Application.SecurityMaster;

/// <summary>
/// Compares a verified exchange package with the receiving Security Master, security by security and
/// by asset-class/currency control totals. Read-only: it never creates, amends or adjusts anything,
/// and every unexplained difference stays in the result.
/// </summary>
/// <remarks>
/// Run before an import it shows what is missing, already present, or held under another identity;
/// run after an import it is the migration's completeness evidence. A security counts as matched only
/// when it has the same Meridian identity, the same asset class and terms, every exported identifier,
/// and is active — matching counts never suffice on their own.
/// </remarks>
public sealed class SecurityMasterExchangeReconciler
{
    private readonly ISecurityMasterStore _store;

    public SecurityMasterExchangeReconciler(ISecurityMasterStore store)
    {
        _store = store ?? throw new ArgumentNullException(nameof(store));
    }

    public async Task<SecurityMasterExchangeReconciliation> ReconcileAsync(
        SecurityMasterExchangePackage package,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(package);
        var now = DateTimeOffset.UtcNow;
        var rows = new List<SecurityMasterExchangeReconciliationRow>(package.Securities.Count);
        var destinationTotals = new Dictionary<(string AssetClass, string Currency), int>();

        var countedSecurities = new HashSet<Guid>();

        foreach (var security in package.Securities)
        {
            ct.ThrowIfCancellationRequested();
            var primary = security.Identifiers.FirstOrDefault(static i => i.IsPrimary) ?? security.Identifiers.FirstOrDefault();
            var candidates = await ClaimantsAsync(security, now, ct).ConfigureAwait(false);
            var sameId = await _store.GetProjectionAsync(security.SecurityId, ct).ConfigureAwait(false);

            SecurityProjectionRecord? destination;
            SecurityMasterExchangeOutcome outcome;
            var otherClaimants = candidates.Where(id => id != security.SecurityId).ToArray();
            if (candidates.Count > 1 || (sameId is not null && otherClaimants.Length > 0))
            {
                // The exported identities resolve to another security as well as (or instead of) this
                // one; picking one would conflate distinct instruments.
                rows.Add(new(security.SecurityId, primary?.Value, SecurityMasterExchangeOutcome.Ambiguous, null,
                    candidates.Union(sameId is null ? [] : [security.SecurityId]).Distinct().OrderBy(static id => id).ToArray(),
                    [], []));
                continue;
            }

            if (sameId is not null)
            {
                destination = sameId;
                outcome = SecurityMasterExchangeOutcome.Matched;
            }
            else if (otherClaimants.Length == 1)
            {
                destination = await _store.GetProjectionAsync(otherClaimants[0], ct).ConfigureAwait(false);
                outcome = SecurityMasterExchangeOutcome.MatchedUnderDifferentId;
            }
            else
            {
                destination = null;
                outcome = SecurityMasterExchangeOutcome.Missing;
            }

            if (destination is null)
            {
                var unresolved = candidates.Count > 0 ? SecurityMasterExchangeOutcome.ProjectionUnavailable : SecurityMasterExchangeOutcome.Missing;
                rows.Add(new(security.SecurityId, primary?.Value, unresolved, null, candidates, [], []));
                continue;
            }

            var differing = new List<string>();
            if (!string.Equals(destination.AssetClass, security.AssetClass, StringComparison.OrdinalIgnoreCase))
                differing.Add("assetClass");
            differing.AddRange(CompareSnapshotTerms("commonTerms", destination.CommonTerms, security.CommonTerms));
            differing.AddRange(CompareSnapshotTerms("assetSpecificTerms", destination.AssetSpecificTerms, security.AssetSpecificTerms));
            if (destination.Status != SecurityStatusDto.Active)
                differing.Add("status");

            var identities = ImportIdentifierComparison.Compare(security.Identifiers, destination.Identifiers, now);
            if (identities.PrimaryDiffers)
                differing.Add("identifiers.primary");

            if (outcome == SecurityMasterExchangeOutcome.Matched && (differing.Count > 0 || identities.Missing.Length > 0))
                outcome = SecurityMasterExchangeOutcome.Differs;

            if (countedSecurities.Add(destination.SecurityId))
            {
                var key = (destination.AssetClass, destination.Currency.ToUpperInvariant());
                destinationTotals[key] = destinationTotals.GetValueOrDefault(key) + 1;
            }

            rows.Add(new(security.SecurityId, primary?.Value, outcome, destination.SecurityId,
                candidates.OrderBy(static id => id).ToArray(), differing, identities.Missing));
        }

        var sourceTotals = package.Securities
            .GroupBy(static s => (s.AssetClass, Currency: (SecurityMasterExchangeReconcilerTerms.Currency(s) ?? "?").ToUpperInvariant()))
            .ToDictionary(static g => g.Key, static g => g.Count());
        var controlTotals = sourceTotals.Keys.Union(destinationTotals.Keys)
            .OrderBy(static k => k.Item1, StringComparer.Ordinal)
            .ThenBy(static k => k.Item2, StringComparer.Ordinal)
            .Select(k => new SecurityMasterExchangeControlTotalComparison(
                k.Item1, k.Item2, sourceTotals.GetValueOrDefault(k), destinationTotals.GetValueOrDefault(k)))
            .ToArray();

        var counts = Enum.GetValues<SecurityMasterExchangeOutcome>()
            .ToDictionary(outcome => outcome, outcome => rows.Count(row => row.Outcome == outcome));
        return new SecurityMasterExchangeReconciliation(
            now, package.ContentSha256, rows.Count, counts, rows, controlTotals, package.Omissions.Count);
    }

    // Both documents are snapshots. An extra term on either side can change the contract.
    private static IEnumerable<string> CompareSnapshotTerms(string prefix, JsonElement destination, JsonElement source)
    {
        if (JsonElement.DeepEquals(destination, source))
            yield break;

        if (destination.ValueKind != JsonValueKind.Object || source.ValueKind != JsonValueKind.Object)
        {
            yield return prefix;
            yield break;
        }

        var keys = destination.EnumerateObject().Select(static p => p.Name)
            .Union(source.EnumerateObject().Select(static p => p.Name), StringComparer.Ordinal)
            .Order(StringComparer.Ordinal);
        foreach (var key in keys)
        {
            if (!source.TryGetProperty(key, out var from) || !destination.TryGetProperty(key, out var to)
                || !JsonElement.DeepEquals(from, to))
            {
                yield return $"{prefix}.{key}";
            }
        }
    }

    private async Task<IReadOnlyList<Guid>> ClaimantsAsync(CreateSecurityRequest security, DateTimeOffset asOf, CancellationToken ct)
    {
        var claimants = new HashSet<Guid>();
        foreach (var identifier in security.Identifiers)
        {
            if (string.IsNullOrWhiteSpace(identifier.Value) || SecurityIdentifierNormalizer.IsExcludedFromAmbiguityPairing(identifier.Kind))
                continue;
            var claims = await _store
                .FindIdentityClaimsAsync(identifier.Kind, identifier.Value, identifier.Provider, asOf, ignoreValidityWindow: false, ct)
                .ConfigureAwait(false);
            foreach (var claim in claims)
                claimants.Add(claim.SecurityId);
        }

        return claimants.ToArray();
    }
}

internal static class SecurityMasterExchangeReconcilerTerms
{
    public static string? Currency(CreateSecurityRequest security)
        => security.CommonTerms.ValueKind == System.Text.Json.JsonValueKind.Object
           && security.CommonTerms.EnumerateObject()
               .FirstOrDefault(static p => string.Equals(p.Name, "currency", StringComparison.OrdinalIgnoreCase)) is { Value.ValueKind: System.Text.Json.JsonValueKind.String } property
            ? property.Value.GetString()
            : null;
}

/// <summary>
/// The read-only review of a received package: verification, the import dry run the governed import
/// would perform, and the reconciliation against the receiving Security Master.
/// </summary>
public sealed record SecurityMasterExchangeReview(
    bool Verified,
    IReadOnlyList<string> VerificationErrors,
    string? ContentSha256,
    SecurityMasterExchangeScope? Scope,
    SecurityMasterImportPlan? ImportPlan,
    SecurityMasterExchangeReconciliation? Reconciliation,
    IReadOnlyList<SecurityMasterExchangeOmission> Omissions,
    IReadOnlyList<string> Notes);

/// <summary>Combines package verification, import planning and reconciliation without writing anything.</summary>
public sealed class SecurityMasterExchangeReviewer
{
    private readonly SecurityMasterImportPlanner _planner;
    private readonly SecurityMasterExchangeReconciler _reconciler;

    public SecurityMasterExchangeReviewer(SecurityMasterImportPlanner planner, SecurityMasterExchangeReconciler reconciler)
    {
        _planner = planner ?? throw new ArgumentNullException(nameof(planner));
        _reconciler = reconciler ?? throw new ArgumentNullException(nameof(reconciler));
    }

    public async Task<SecurityMasterExchangeReview> ReviewAsync(string packageContent, string actor, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(actor);
        var read = SecurityMasterExchangePackageReader.Read(packageContent);
        if (!read.IsValid || read.Package is null)
        {
            return new SecurityMasterExchangeReview(false, read.Errors, null, null, null, null, [], []);
        }

        var package = read.Package;
        var plan = await _planner.PlanAsync(packageContent, "json", actor, ct).ConfigureAwait(false);
        var reconciliation = await _reconciler.ReconcileAsync(package, ct).ConfigureAwait(false);
        return new SecurityMasterExchangeReview(
            true, [], package.ContentSha256, package.Scope, plan, reconciliation, package.Omissions, package.Notes);
    }
}
