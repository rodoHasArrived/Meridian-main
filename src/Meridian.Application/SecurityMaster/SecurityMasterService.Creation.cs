using Meridian.Contracts.SecurityMaster;
using Meridian.FSharp.SecurityMasterInterop;
using Meridian.Storage.SecurityMaster;
using Microsoft.Extensions.Logging;

namespace Meridian.Application.SecurityMaster;

public sealed partial class SecurityMasterService
{
    /// <summary>
    /// Everything a create checks before it writes: the canonical class, unambiguous classification
    /// text, the profile override, the F# domain invariants, profile-catalog validity and asset-pack
    /// admission. Each refusal throws <see cref="SecurityMasterWriteRefusedException"/>. Shared by the
    /// create itself and its dry run (<see cref="DryRunCreateAsync"/>), so the two cannot drift.
    /// </summary>
    private async Task<PreparedCreate> PrepareCreateAsync(CreateSecurityRequest request, CancellationToken ct)
    {
        await _termsCapabilityVerifier.VerifyAsync(ct).ConfigureAwait(false);
        // A registered alias names its catalog class: canonicalize once at the boundary so the
        // profile override, the codec and the recorded event all see the class the record will carry.
        request = request with { AssetClass = SecurityAssetClassCatalog.Canonicalize(request.AssetClass) };
        EnsureClassificationTextIsUnambiguous(request.AssetClass, request.AssetSpecificTerms);
        EnsureStructuredCreditTermsAreDeclared(request.AssetClass, request.AssetSpecificTerms);
        if (SecurityAssetClassCatalog.GetOrDefault(request.AssetClass).CarriesBondCouponStructure
            && request.AssetSpecificTerms.ValueKind == System.Text.Json.JsonValueKind.Object
            && OrphanedCouponStructure(request.AssetSpecificTerms) is { Length: > 0 } orphaned)
        {
            throw new SecurityMasterWriteRefusedException(
                $"The selected couponType cannot retain {string.Join(", ", orphaned)}. Supply only fields supported by that coupon type.");
        }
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

    /// <summary>
    /// Refuses a structured-credit create that supplies a term the schema does not declare. The codec
    /// ignores such a key, so the operator would be told the create succeeded and the term would be gone.
    /// </summary>
    private static void EnsureStructuredCreditTermsAreDeclared(string assetClass, System.Text.Json.JsonElement terms)
    {
        if (!SecurityStructuredCreditSupport.AppliesTo(assetClass)
            || terms.ValueKind != System.Text.Json.JsonValueKind.Object
            || SecurityTermsEnvelope.IsProfileGovernedPayload(assetClass, terms))
            return;

        var declared = SecurityAssetTermsSchema.Fields(assetClass)
            .SelectMany(static field => field.Aliases.Prepend(field.Key))
            .Concat([SecurityTermsEnvelope.SchemaVersionKey, SecurityTermsEnvelope.FormatKey,
                SecurityTermsEnvelope.AssetClassTermsVersionKey, SecurityTermsEnvelope.RetainedEconomicTermsKey])
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var unknown = terms.EnumerateObject()
            .Where(property => SecurityAssetTermsSchema.IsPopulatedTermValue(property.Value) && !declared.Contains(property.Name))
            .Select(static property => property.Name)
            .ToArray();
        if (unknown.Length > 0)
        {
            throw new SecurityMasterWriteRefusedException(
                $"{assetClass} does not store {string.Join(", ", unknown.Select(static name => $"'{name}'"))}. "
                + "Nothing was created; correct the field name or remove it.");
        }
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
            return new SecurityMasterCreateDryRun(null, refusal.Message);
        }
    }

    private async Task<SecurityMasterCreateResult> ExecuteCreateAsync(CreateSecurityRequest request, CancellationToken ct, bool approvedPublication = false, bool isImportBatch = false)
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
                if (_store is ISecurityIdentityClaimGuard guard)
                {
                    await guard.LockIdentityClaimsAsync(request.SecurityId, request.Identifiers, ct).ConfigureAwait(false);
                    if (isImportBatch)
                        await SecurityImportValidation.EnsureUnclaimedAsync(_store, request.Identifiers, ct).ConfigureAwait(false);
                    else if (approvedPublication)
                    {
                        foreach (var id in request.Identifiers)
                            await SecurityMasterIdentifierChange.EnsureAvailableAsync(_store, request.SecurityId,
                                id.Kind, id.Value, id.Provider, id.ValidFrom, ct, id.ValidTo).ConfigureAwait(false);
                    }
                }
                await _eventStore.AppendAsync(request.SecurityId, expectedVersion: 0, [envelope], ct).ConfigureAwait(false);
                try
                {
                    await _store.UpsertProjectionAsync(projection, ct).ConfigureAwait(false);
                }
                catch (Npgsql.PostgresException ex) when (ex.SqlState == Npgsql.PostgresErrorCodes.UniqueViolation
                    && ex.ConstraintName is "ux_securities_normalized_primary_identifier" or "ux_securities_primary_identifier")
                {
                    // The event append and projection roll back together. Never release a retired
                    // primary or silently create a different identity to recover a holding.
                    throw new SecurityMasterWriteRefusedException(
                        "This primary identifier is already reserved. Review the existing security and request a governed restore if it was retired in error.", ex);
                }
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

        // A create may run inside an outer approval transaction.
        if (_corporateActionRefresh is not null && _options.EnableCorporateActionRefresh)
        {
            await PostgresSecurityMasterMutation.AfterCommitAsync(projection.SecurityId, () =>
            {
                TryScheduleCorporateActionRefresh(projection, request.EffectiveFrom);
                return Task.CompletedTask;
            }).ConfigureAwait(false);
        }

        return new SecurityMasterCreateResult(SecurityMasterMapping.ToDetail(projection), conflictIds);
    }

}

/// <summary>
/// The outcome of <see cref="SecurityMasterService.DryRunCreateAsync"/>: the projection the create would
/// write, or the refusal message (one or more <c>[code] message</c> parts) that would stop it.
/// </summary>
public sealed record SecurityMasterCreateDryRun(SecurityProjectionRecord? Projection, string? Refusal);
