using static Meridian.Contracts.Text.TextPrimitives;
using System.Text.Json;
using Meridian.Contracts.AccountingSystem;
using Meridian.Contracts.Integrity;
using Meridian.Contracts.Ledger;
using Meridian.ProviderSdk.AccountingSystem;

namespace Meridian.FinancialOperations.AccountingSystem;

public sealed partial class AccountingSystemIntegrationService
{
    private static async Task<string?> ConnectionIdAsync(IAccountingSystemProvider provider, CancellationToken ct)
    {
        // Never persist a credential, connection string or provider status text as a scope key.
        if (provider is not IAccountingSystemConnectionMetadataProvider source)
            return provider.Capabilities.RequiresCredentials ? null : LocalSourceId(provider.ProviderId);
        var metadata = await source.GetConnectionMetadataAsync(ct).ConfigureAwait(false);
        if (metadata is null || !SameId(metadata.ProviderId, provider.ProviderId) || string.IsNullOrWhiteSpace(metadata.CompanyId)
            || provider.Capabilities.RequiresCredentials && (!metadata.HasLocalConfig || !metadata.HasRefreshToken ||
                metadata.MissingFields.Count > 0 || string.IsNullOrWhiteSpace(metadata.Environment)))
            return null;
        var companyKey = Sha256Digest.Compute(JsonSerializer.SerializeToUtf8Bytes(new
        {
            provider = NormalizeProviderId(provider.ProviderId),
            environment = metadata.Environment?.Trim(),
            company = metadata.CompanyId.Trim()
        }));
        return metadata.LedgerPartitionId is { } partition
            ? Sha256Digest.ComputeUtf8(companyKey + ":" + partition)
            : companyKey;
    }

    internal static string LocalSourceId(string providerId)
        => Sha256Digest.ComputeUtf8("local-external-gl:" + NormalizeProviderId(providerId));

    internal async Task<string?> CurrentConnectionIdAsync(string providerId, CancellationToken ct)
        => SameId(providerId, TrialBalanceFileSchema.ProviderId) ? LocalSourceId(providerId)
            : await ConnectionIdAsync(await ResolveProviderAsync(providerId, ct).ConfigureAwait(false), ct).ConfigureAwait(false);

    internal static void RequireReviewScope(ExternalGlReviewScope scope)
    {
        ArgumentNullException.ThrowIfNull(scope);
        if (scope.LedgerBookId == Guid.Empty || new[] { scope.TenantId, scope.CompanyId, scope.FundProfileId, scope.ProviderId }
            .Any(id => string.IsNullOrWhiteSpace(id) || id != id.Trim() || id.Contains('|') || id.Length > 200))
            throw new ArgumentException("External GL review requires an exact tenant, company, provider, fund and book.");
    }

    private static bool SameId(string? left, string? right)
        => string.Equals(left, right, StringComparison.OrdinalIgnoreCase);

    private static bool Matches(ExternalGlReviewScope scope, string? tenant, string? company,
        string provider, string fund, Guid? book)
        => SameId(scope.TenantId, tenant) && SameId(scope.CompanyId, company) && SameId(scope.ProviderId, provider)
            && SameId(scope.FundProfileId, fund) && scope.LedgerBookId == book;

    private AccountingSystemIntegrationStateStore ReviewStore => _stateStore
        ?? throw new InvalidOperationException("A retained external GL review store is required.");

    /// <summary>Read only retained documents. No provider calls, fallback previews or latest-row substitutions.</summary>
    public ExternalGlReviewHistoryDto ReviewHistory(ExternalGlReviewScope scope, DateOnly? start = null, DateOnly? end = null,
        string? connectionId = null, int offset = 0, int limit = 50)
    {
        RequireReviewScope(scope);
        if (offset < 0 || limit is < 1 or > 200 || start > end)
            throw new ArgumentException("Select a valid date range and a page of at most 200 revisions.");
        var rows = ReviewEvidence(scope).Select(item => item.Revision)
            .Where(row => (start is null || row.PeriodEnd is null || row.PeriodEnd >= start)
                && (end is null || row.PeriodStart is null || row.PeriodStart <= end)
                && (connectionId is null || row.ConnectionId == connectionId))
            .OrderByDescending(row => row.RecordedAtUtc).ThenByDescending(row => row.Sequence)
            .ThenBy(row => row.RevisionId, StringComparer.Ordinal).ToArray();
        return new(rows.Skip(offset).Take(limit).ToArray(), rows.Length, offset, limit);
    }

    public ExternalGlReviewEvidenceDto? ReviewRevision(ExternalGlReviewScope scope, string revisionId)
    {
        RequireReviewScope(scope);
        if (!Sha256Digest.IsCanonical(revisionId))
            throw new ArgumentException("Select a retained external GL revision.");
        return ReviewEvidence(scope, revisionId).SingleOrDefault();
    }

    internal IEnumerable<ExternalGlReviewEvidenceDto> ImportEvidence(ExternalGlReviewScope scope, string? revisionId = null)
    {
        RequireReviewScope(scope);
        var key = ImportKey(scope.ProviderId, scope.FundProfileId, scope.LedgerBookId, scope.TenantId, scope.CompanyId);
        foreach (var row in ReviewStore.History<AccountingSystemImportDetailDto>(ImportsCollection, k => SameId(k, key), JsonOptions, revisionId))
        {
            var s = row.Value.Summary;
            if (Matches(scope, s.TenantId, s.CompanyId, s.ProviderId, s.FundProfileId, s.LedgerBookId))
                yield return new(new("Import", row.RevisionId, row.Sequence, s.ImportId, s.ImportedAtUtc,
                    s.State.ToString(), s.SourceConnectionId, s.PeriodStart, s.PeriodEnd, s.ContentHash, null), Import: row.Value);
        }
    }

    private IEnumerable<ExternalGlReviewEvidenceDto> ReviewEvidence(ExternalGlReviewScope scope, string? revisionId = null)
    {
        foreach (var import in ImportEvidence(scope, revisionId))
            yield return import;

        RefreshRetainedState();
        var profileKeys = _mappingProfiles.Where(pair => Matches(scope, pair.Value.TenantId, pair.Value.CompanyId,
            pair.Value.ProviderId, pair.Value.FundProfileId, pair.Value.LedgerBookId)).Select(pair => pair.Key)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var row in ReviewStore.History<ScopedExternalGlMappingProfile>(MappingProfilesCollection, profileKeys.Contains, JsonOptions, revisionId))
        {
            var m = row.Value;
            if (Matches(scope, m.TenantId, m.CompanyId, m.ProviderId, m.FundProfileId, m.LedgerBookId))
                yield return new(new("Mapping", row.RevisionId, row.Sequence, m.Profile.ProfileId, m.Profile.UpdatedAtUtc,
                    m.Profile.CertificationState.ToString(), null, null, null, GetOnboardingMappingVersion(m.Profile), m.Actor),
                    Mapping: m.Profile, MappingEvidence: m.EvidenceLinks);
        }

        var packageKeys = _exportPackages.Where(pair => Matches(scope, pair.Value.TenantId, pair.Value.CompanyId,
            pair.Value.ProviderId, pair.Value.FundProfileId, pair.Value.LedgerBookId)).Select(pair => pair.Key)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var row in ReviewStore.History<ExternalGlExportPackageDto>(ExportPackagesCollection, packageKeys.Contains, JsonOptions, revisionId))
        {
            var e = row.Value;
            if (Matches(scope, e.TenantId, e.CompanyId, e.ProviderId, e.FundProfileId, e.LedgerBookId))
                yield return new(new("Export", row.RevisionId, row.Sequence, e.ExportPackageId,
                    e.Certification?.RecordedAtUtc ?? e.CreatedAtUtc, e.Certification?.State.ToString() ?? "Draft", null,
                    e.PeriodStart, e.PeriodEnd, e.ReconciliationSnapshotHash, e.Certification?.Actor ?? e.CreatedBy), Export: e);
        }
    }

    internal async Task<AccountingSystemImportDetailDto> ImportForReviewAsync(
        AccountingSystemImportRequestDto request, string? operation, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        RefreshRetainedState();
        request ??= new AccountingSystemImportRequestDto();
        var provider = await ResolveProviderAsync(request.ProviderId, ct).ConfigureAwait(false);
        var expected = request.PersistPreview && !string.IsNullOrWhiteSpace(request.FundProfileId)
            ? AccountingSystemIntegrationStateStore.Capture(_latestImports, ImportKey(provider.ProviderId, request.FundProfileId,
                request.LedgerBookId, NormalizeOptional(request.TenantId), NormalizeOptional(request.CompanyId)), JsonOptions) : null;
        var connection = await ConnectionIdAsync(provider, ct).ConfigureAwait(false);
        var detail = await provider.ImportAsync(request, ct).ConfigureAwait(false);
        if (detail.Summary.State == AccountingSystemImportStateDto.Failed
            || connection != await ConnectionIdAsync(provider, ct).ConfigureAwait(false))
            throw new InvalidOperationException("The provider import failed or its company changed during the read.");
        detail = detail with { Summary = detail.Summary with { SourceConnectionId = connection, ReviewOperationId = operation } };
        var tenantId = NormalizeOptional(request.TenantId);
        var companyId = NormalizeOptional(request.CompanyId);
        detail = NormalizeImportedDetail(provider, request, detail, tenantId, companyId);

        if (request.PersistPreview)
        {
            var summary = detail.Summary;
            await using var write = summary.LedgerBookId is { } bookId && tenantId is not null && companyId is not null
                ? await EnterReviewMutationAsync(new(summary.ProviderId, summary.FundProfileId, bookId, tenantId, companyId),
                    summary.PeriodStart, summary.PeriodEnd, true, ct).ConfigureAwait(false)
                : null;
            await RetainAsync(
                ImportsCollection,
                _latestImports,
                ImportKey(detail.Summary.ProviderId, detail.Summary.FundProfileId, detail.Summary.LedgerBookId, tenantId, companyId),
                detail,
                ct, expected).ConfigureAwait(false);
        }

        return detail;
    }

}
