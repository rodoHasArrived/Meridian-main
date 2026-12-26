using Meridian.Contracts.SecurityMaster;
using Meridian.FSharp.SecurityMasterInterop;
using Meridian.Storage.SecurityMaster;
using Microsoft.Extensions.Logging;

namespace Meridian.Application.SecurityMaster;

public sealed partial class SecurityMasterService
{
    /// <summary>
    /// Everything a create checks before it writes: the canonical class, unambiguous classification
    /// text, declared terms, the profile override, the F# domain invariants, profile-catalog validity and asset-pack
    /// admission. Each refusal throws <see cref="SecurityMasterWriteRefusedException"/>. Shared by the
    /// create itself and its dry run (<see cref="ValidateCreateAsync"/>), so the two cannot drift.
    /// </summary>
    private async Task<PreparedCreate> PrepareCreateAsync(CreateSecurityRequest request, CancellationToken ct)
    {
        await _termsCapabilityVerifier.VerifyAsync(ct).ConfigureAwait(false);
        // A registered alias names its catalog class: canonicalize once at the boundary so the
        // profile override, the codec and the recorded event all see the class the record will carry.
        request = request with
        {
            AssetClass = SecurityAssetClassCatalog.Canonicalize(request.AssetClass),
            CommonTerms = AdmitStatedCurrency(request.CommonTerms, "Nothing was created")
        };
        EnsureClassificationTextIsUnambiguous(request.AssetClass, request.AssetSpecificTerms);
        EnsureCreateTermsAreDeclared(request);
        // Resolve the submitted profile and refuse contradictory metadata before domain mapping.
        var assetClassOverride = GetProfileBackedAssetClassOverride(request.AssetClass, request.AssetSpecificTerms);
        var result = SecurityMasterCommandFacade.Create(MapRequestOrRefuse(() => SecurityMasterMapping.ToCreateCommand(request)));
        var assetTermsOverride = GetProfileBackedAssetSpecificTermsOverride(request.AssetSpecificTerms);
        var projection = CreateProjectionFromResult(
            result,
            aliases: null,
            assetClassOverride,
            assetTermsOverride);
        EnsureProfileBackedTermsAreCatalogValid(projection, request.EffectiveFrom);
        SecurityAssetPackAdmission.EnsureAdmitted(projection, request.EffectiveFrom);
        return new PreparedCreate(request, result, assetClassOverride, assetTermsOverride, projection);
    }

    private sealed record PreparedCreate(
        CreateSecurityRequest Request,
        SecurityMasterCommandResultWrapper Result,
        string? AssetClassOverride,
        System.Text.Json.JsonElement? AssetTermsOverride,
        SecurityProjectionRecord Projection);

    /// <summary>
    /// Dry run of <see cref="CreateAsync"/> (Security Master review Priority 3): runs every refusal the
    /// create would and returns the projection it would write, or the refusal. Writes nothing.
    /// </summary>
    public async Task<SecurityMasterCreateDryRun> DryRunCreateAsync(CreateSecurityRequest request, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        try
        {
            var prepared = await PrepareCreateAsync(request, ct).ConfigureAwait(false);
            return new SecurityMasterCreateDryRun(prepared.Projection, null);
        }
        catch (SecurityMasterWriteRefusedException refusal)
        {
            return new SecurityMasterCreateDryRun(null, refusal.Message)
            {
                RefusalCode = refusal.Code,
                RefusedFields = refusal.AffectedFields
            };
        }
    }

    private async Task<SecurityMasterCreateResult> ExecuteCreateAsync(CreateSecurityRequest request, CancellationToken ct, bool approvedPublication = false)
    {
        var (preparedRequest, result, assetClassOverride, assetTermsOverride, projection) =
            await PrepareCreateAsync(request, ct).ConfigureAwait(false);
        request = preparedRequest;
        // S2-B3: with no profile-backed override the projection's flat document is exactly the
        // codec serialization of the command result's typed record, so the economic record derives
        // from that record directly instead of re-decoding the document it just produced. An
        // override replaces the class or terms after the domain command, so only the overridden
        // document is authoritative there.
        var economic = assetClassOverride is null && assetTermsOverride is null
            ? SecurityEconomicDefinitionAdapter.ToEconomicRecord(result.Snapshot!.Record, projection)
            : SecurityEconomicDefinitionAdapter.ToEconomicRecord(projection);
        var envelope = SecurityMasterMapping.ToEventEnvelope(
            economic,
            "SecurityCreated",
            request.UpdatedBy,
            request.SourceSystem,
            request.Reason,
            projection.Version,
            validFrom: request.EffectiveFrom,
            approvedRevisionId: approvedPublication && Guid.TryParse(request.SourceRecordId, out var revisionId) ? revisionId : null);

        // Creation is the first canonical write of every governed field the record supplies, so it
        // seeds the per-field attribution the same way an amend does — diffed against an empty
        // baseline instead of a previous revision.
        var seededGovernedFields = SecurityMasterConflictDetection.ChangedGovernedFieldPaths(
            CreateEmptyGovernedBaseline(projection), projection, _assetProfileCatalog);
        SecurityProjectionRecord? persistedProjection;
        if (_canonicalWriteScope.IsAtomic)
        {
            await _canonicalWriteScope.ExecuteAsync(request.SecurityId, async () =>
            {
                await _eventStore.AppendAsync(request.SecurityId, expectedVersion: 0, [envelope], ct).ConfigureAwait(false);
                await _store.UpsertProjectionAsync(projection, ct).ConfigureAwait(false);
                await RecordFieldLineageInScopeAsync([], seededGovernedFields, projection, ct).ConfigureAwait(false);
                return true;
            }, ct).ConfigureAwait(false);
            persistedProjection = await OnProjectionCommittedAsync(projection.SecurityId).ConfigureAwait(false);
        }
        else
        {
            await _eventStore.AppendAsync(request.SecurityId, expectedVersion: 0, [envelope], ct).ConfigureAwait(false);
            await _store.UpsertProjectionAsync(projection, ct).ConfigureAwait(false);
            persistedProjection = await OnProjectionCommittedAsync(projection.SecurityId).ConfigureAwait(false);
            await TryRecordCanonicalFieldAttributionAsync(seededGovernedFields, projection, _serviceCts.Token).ConfigureAwait(false);
        }
        await SaveSnapshotIfNeededAsync(economic, _serviceCts.Token).ConfigureAwait(false);

        IReadOnlyList<Guid>? conflictIds = null;
        if (persistedProjection is not null)
        {
            var opened = await TryRecordConflictsAsync(persistedProjection, request.SecurityId, _serviceCts.Token).ConfigureAwait(false);
            // A racing amendment may already have replaced the accepted revision.
            if (persistedProjection.Version == projection.Version)
                conflictIds = opened;
        }

        // Enqueue a best-effort corporate action backfill for the newly-created security so
        // that historical corp action data is available immediately for backtesting.
        if (_corporateActionFetcher is not null)
        {
            var ticker = projection.PrimaryIdentifierValue;
            var securityId = projection.SecurityId;
            var ct2 = _serviceCts.Token;
            _ = Task.Run(async () =>
            {
                try
                {
                    await _corporateActionFetcher.FetchAndPersistAsync(ticker, securityId, ct2)
                        .ConfigureAwait(false);
                }
                catch (OperationCanceledException) { }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex,
                        "Background corporate action sync failed for new security {Ticker} ({SecurityId})",
                        ticker, securityId);
                }
            }, ct2);
        }

        return new SecurityMasterCreateResult(SecurityMasterMapping.ToDetail(projection), conflictIds);
    }

}

/// <summary>
/// The outcome of <see cref="SecurityMasterService.DryRunCreateAsync"/>: the projection the create would
/// write, or the refusal message (one or more <c>[code] message</c> parts) that would stop it.
/// </summary>
public sealed record SecurityMasterCreateDryRun(SecurityProjectionRecord? Projection, string? Refusal)
{
    /// <summary>The refusal's own stable code; null when the message carries its codes itself.</summary>
    public string? RefusalCode { get; init; }

    /// <summary>The request paths the refusal is about.</summary>
    public IReadOnlyList<string> RefusedFields { get; init; } = [];
}
