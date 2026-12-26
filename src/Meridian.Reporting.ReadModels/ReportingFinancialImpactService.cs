using System.Collections.Immutable;
using System.Data.Common;
using System.Text.Json;
using Meridian.Contracts.Integrity;
using Meridian.Ledger;
using Meridian.Reporting;

namespace Meridian.Ui.Shared.Services;

/// <summary>Authenticated security-to-report lookup supplied by the compatibility workflow adapter.</summary>
public interface IFinancialSecurityReportLookup
{
    ImmutableArray<FinancialReportLineReferenceDto> Read(Guid security, string fundId, ReportAccessQueryContext access);
}

/// <summary>
/// A cache can accelerate a verified run, never enumerate the report population or authorize a read.
/// All candidates come from the tenant's run authority and must pass their own immutable access policy.
/// </summary>
public sealed partial class ReportingFinancialImpactService(
    ReportingIncomeComparisonService evidence,
    IFinancialDependencyIndex? index = null,
    IReportingReconciliationEvidenceStore? reconciliation = null,
    IFinancialSecurityReportLookup? securityLookup = null,
    IFinancialCorrectionAuthority? correctionAuthority = null)
{
    public async Task<FinancialDependencyResultDto> FindAsync(
        FinancialDependencyRequestDto request, ReportAccessQueryContext access,
        bool rebuild = false, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(request.Source);
        request.Source.Validate();
        var anchor = Anchor(request.RunId, access);
        var scope = anchor.OperationalScope!;
        var gaps = new HashSet<string>(StringComparer.Ordinal);
        var matches = new List<FinancialDependencyRunDto>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var receipts = new Dictionary<string, ReportingReconciliationEvidenceReceipt?>(StringComparer.Ordinal);
        const int pageSize = IReportingGovernanceTransaction.MaximumRunReadBatchSize;
        for (var offset = 0; ; offset += pageSize)
        {
            ct.ThrowIfCancellationRequested();
            var page = evidence.ReadPage(access, offset, pageSize);
            var candidates = page.Select(snapshot => snapshot.Manifest)
                .Where(manifest => manifest.OperationalScope is { } other
                    && scope == (other with { PeriodId = scope.PeriodId })
                    && ReportAccessPolicyEvaluator.Evaluate(manifest, access).IsAccessible).ToArray();
            if (candidates.Any(manifest => !seen.Add(manifest.RunId)))
                throw new ReportingGovernanceConcurrencyException("The retained population changed during discovery. Retry the query.");
            var governed = await evidence.GovernedAsync(scope.TenantId, candidates.Select(item => item.RunId).ToArray(), ct)
                .ConfigureAwait(false);
            var keys = candidates.ToDictionary(item => item.RunId, FinancialDependencyProjection.Key);
            IReadOnlyDictionary<FinancialDependencyKey, FinancialDependencyMembership>? cache = null;
            if (!rebuild && index is not null)
            {
                try
                {
                    cache = await index.ReadAsync(keys.Values.OfType<FinancialDependencyKey>().ToArray(), ct).ConfigureAwait(false);
                }
                catch (Exception ex) when (CacheUnavailable(ex))
                {
                    gaps.Add("The dependency index is unavailable. Discovery used retained populations.");
                }
            }

            foreach (var manifest in candidates)
            {
                ct.ThrowIfCancellationRequested();
                var run = governed.GetValueOrDefault(manifest.RunId);
                if (run is not null && (run.Scope != manifest.OperationalScope || run.Snapshot.SnapshotHash != manifest.CertifiedSnapshot?.SnapshotHash
                    || run.Access.PolicyHash != manifest.ImmutableAccessScope?.PolicyHash
                    || !ReportAccessPolicyEvaluator.Evaluate(manifest with { ImmutableAccessScope = run.Access }, access).IsAccessible))
                    throw new ReportingGovernanceException("A report's governed scope or publication identity no longer matches the retained snapshot.");
                var label = ReportingIncomeComparisonEngine.Describe(manifest, run) with { Grids = [] };
                var key = keys[manifest.RunId];
                if (key is null)
                {
                    Unknown("A verified ledger population is unavailable. Check the original evidence before excluding this report.");
                    continue;
                }
                var membership = cache?.GetValueOrDefault(key);
                if (membership is null || membership.Key != key || membership.Links.IsDefaultOrEmpty
                    || membership.Gaps.IsDefault || !membership.Links.Any(link => link.To == new FinancialReferenceDto("Report", key.RunId)))
                {
                    try
                    {
                        membership = FinancialDependencyProjection.Build(manifest, ct);
                    }
                    catch (Exception ex) when (ex is InvalidDataException or ReportingGovernanceException
                        or LedgerValidationException or JsonException or ArgumentException)
                    {
                        Unknown("The retained membership could not be verified. Review the scope and recertify before excluding this report.");
                        continue;
                    }
                    if (index is not null)
                    {
                        try
                        {
                            await index.StoreAsync(membership, ct).ConfigureAwait(false);
                        }
                        catch (Exception ex) when (CacheUnavailable(ex))
                        {
                            gaps.Add("A rebuilt membership could not be cached. The retained report was used directly.");
                        }
                    }
                }

                var links = membership.Links.ToBuilder();
                var warnings = membership.Gaps.ToBuilder();
                var report = new FinancialReferenceDto("Report", key.RunId);
                AddPublication(report, run, links);
                if (request.Source.Kind is "ReconciliationCase" or "Evidence" ||
                    links.Any(edge => edge.From == request.Source || edge.To == request.Source))
                    await AddCasesAsync(manifest, receipts, links, warnings, ct).ConfigureAwait(false);
                var trace = FinancialDependencyProjection.Trace(request.Source, links, ct);
                if (trace.IsEmpty && !links.Any(edge => edge.To == request.Source))
                {
                    if (warnings.Count > 0)
                        Unknown(string.Join(" ", warnings));
                    continue;
                }
                // A queried leaf such as a released file still has an incoming membership.
                if (trace.IsEmpty)
                    trace = [.. links.Where(edge => edge.To == request.Source)];
                var confidence = request.Source == report || trace.Any(link => link.To == report && !link.Potential)
                    || request.Source.Kind is "Artifact" or "Release" ? "Exact" : "Potential";
                matches.Add(new(label, key.SnapshotHash, confidence, trace, warnings.ToImmutable()));

                void Unknown(string detail) => matches.Add(new(label, manifest.CertifiedSnapshot?.SnapshotHash,
                    "Unverified", [], [detail]));
            }
            if (page.Count < pageSize)
                break;
        }

        if (!seen.Contains(anchor.RunId))
            throw new ReportingGovernanceConcurrencyException("The selected report disappeared during discovery. Retry the query.");
        var ordered = matches.OrderBy(row => row.Report.RunId, StringComparer.Ordinal).ToImmutableArray();
        ImmutableArray<FinancialReportLineReferenceDto> related = [];
        if (request.Source.Kind == "Security" && Guid.TryParse(request.Source.Id, out var security) && securityLookup is not null)
        {
            related = securityLookup.Read(security, scope.FundId!, access);
            if (!related.IsEmpty)
                gaps.Add("Related published lines share the security and fund. Verify the legacy book scope separately.");
        }
        if (ordered.Length == 0)
            gaps.Add("No visible retained link was found. Unrecorded or inaccessible dependencies cannot be ruled out.");
        var result = new FinancialDependencyResultDto(request.Source, FinancialDependencyMembership.Version, "", ordered, [])
        { RelatedReportLines = related };
        var fingerprint = Sha256Digest.Compute(JsonSerializer.SerializeToUtf8Bytes(result,
            FinancialDependencyJsonContext.Default.FinancialDependencyResultDto));
        return result with { PopulationHash = fingerprint, Gaps = [.. gaps.Order(StringComparer.Ordinal)] };
    }

    internal ReportingOutputManifest Anchor(string runId, ReportAccessQueryContext access)
    {
        ReportingIncomeComparisonService.RequireBound(access);
        var manifest = evidence.AuthorizedManifest(runId, access);
        if (manifest.OperationalScope is not { FundId: { Length: > 0 } } scope
            || scope.TenantId != access.TenantId || scope.CompanyId != access.CompanyId || string.IsNullOrWhiteSpace(scope.BookId))
            throw new UnauthorizedAccessException("A reporting fund, ledger book and bound tenant scope are required.");
        return manifest;
    }

    private async ValueTask AddCasesAsync(ReportingOutputManifest manifest,
        Dictionary<string, ReportingReconciliationEvidenceReceipt?> receipts,
        ImmutableArray<FinancialDependencyLinkDto>.Builder links, ImmutableArray<string>.Builder warnings, CancellationToken ct)
    {
        var source = manifest.AuthoritativeSource!;
        var snapshot = manifest.CertifiedSnapshot!;
        if (!receipts.TryGetValue(source.CheckpointHash, out var receipt))
        {
            if (reconciliation is not null)
            {
                try
                {
                    receipt = await reconciliation.GetExactAsync(source.TenantId, source.OrganizationId, source.CompanyId,
                        source.FundId, source.LedgerBookId, source.AccountingPeriodId, source.AccountingBasis, source.AsOfDate,
                        source.CheckpointId, source.CheckpointHash, ct).ConfigureAwait(false);
                }
                catch (Exception ex) when (CacheUnavailable(ex))
                {
                    warnings.Add("Reconciliation case evidence could not be verified.");
                }
            }
            receipts[source.CheckpointHash] = receipt;
        }
        if (receipt is null || receipt.TenantId != source.TenantId || receipt.CompanyId != source.CompanyId
            || receipt.OrganizationId != source.OrganizationId || receipt.FundId != source.FundId
            || receipt.LedgerBookId != source.LedgerBookId || receipt.AccountingPeriodId != source.AccountingPeriodId
            || receipt.SourceCheckpointId != source.CheckpointId || receipt.SourceCheckpointHash != source.CheckpointHash
            || receipt.ReconciliationCheckpointId != snapshot.ReconciliationCheckpointId
            || receipt.ReconciliationCheckpointHash != snapshot.ReconciliationCheckpointHash)
        {
            warnings.Add("Case-level reconciliation evidence is unavailable for the retained checkpoint.");
            return;
        }

        var reconciled = new FinancialReferenceDto("Reconciliation", receipt.ReconciliationCheckpointId);
        foreach (var item in receipt.BreakEvidence.IsDefault ? [] : receipt.BreakEvidence)
        {
            var subject = new FinancialReferenceDto("ReconciliationCase", item.BreakId);
            links.Add(new(subject, reconciled, "Case checkpoint"));
            links.Add(new(reconciled, subject, "Review related break", true));
            foreach (var id in item.EvidenceIds)
                links.Add(new(new("Evidence", id), subject, "Break evidence"));
        }
    }

    private static void AddPublication(FinancialReferenceDto report, GovernedReportingRun? run,
        ImmutableArray<FinancialDependencyLinkDto>.Builder links)
    {
        if (run?.Release is not { } released)
            return;
        var release = new FinancialReferenceDto("Release", released.ManifestHash);
        links.Add(new(report, release, $"Revision {run.Revision}"));
        foreach (var file in released.Artifacts)
            links.Add(new(release, new("Artifact", file.ArtifactHash), file.ArtifactId));
    }

    private static bool CacheUnavailable(Exception exception) =>
        exception is DbException or IOException or TimeoutException or InvalidDataException;
}
