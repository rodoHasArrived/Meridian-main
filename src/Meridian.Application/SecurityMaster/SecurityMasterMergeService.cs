using Meridian.Contracts.SecurityMaster;
using Meridian.Storage.SecurityMaster;
using Microsoft.Extensions.Logging;

namespace Meridian.Application.SecurityMaster;

/// <summary>Request to merge a duplicate security into a survivor (review C1).</summary>
public sealed record MergeSecuritiesRequest(
    Guid RetiredSecurityId,
    Guid SurvivorSecurityId,
    long ExpectedRetiredVersion,
    string Actor,
    string Reason);

/// <summary>Outcome of a merge.</summary>
public sealed record MergeSecuritiesResult(
    Guid RetiredSecurityId,
    Guid SurvivorSecurityId,
    bool RetiredWasDeactivated,
    DateTimeOffset MergedAt);

/// <summary>
/// Review C1 survivorship (owner decision 2026-11-25: redirect). Merging retires the duplicate's stream
/// through the governed deactivation path with a <c>MergedInto</c> reason and records a redirect that
/// identifier resolution follows. Lots, positions and journals keep the retired SecurityId and their
/// history; nothing is re-keyed. The operation is idempotent: retrying after a partial failure skips the
/// deactivation and records the redirect.
/// </summary>
public sealed class SecurityMasterMergeService
{
    /// <summary>Source system stamped on the merge's deactivation event.</summary>
    public const string MergeSourceSystem = "SecurityMasterMerge";

    private readonly ISecurityMasterService _service;
    private readonly ISecurityMasterStore _store;
    private readonly ISecurityMasterRedirectStore _redirects;
    private readonly ILogger<SecurityMasterMergeService> _logger;

    public SecurityMasterMergeService(
        ISecurityMasterService service,
        ISecurityMasterStore store,
        ISecurityMasterRedirectStore redirects,
        ILogger<SecurityMasterMergeService> logger)
    {
        _service = service ?? throw new ArgumentNullException(nameof(service));
        _store = store ?? throw new ArgumentNullException(nameof(store));
        _redirects = redirects ?? throw new ArgumentNullException(nameof(redirects));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    public Task<MergeSecuritiesResult> MergeAsync(MergeSecuritiesRequest request, CancellationToken ct = default)
    {
        if (_service is SecurityMasterService canonical)
            canonical.EnsureDirectRetirementAllowed();
        return MergeCoreAsync(request, null, null, null, ct);
    }

    internal async Task<MergeSecuritiesResult> MergeCoreAsync(MergeSecuritiesRequest request, Guid? revisionId,
        long? survivorVersion, DateTimeOffset? effectiveAt, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentException.ThrowIfNullOrWhiteSpace(request.Actor);
        if (string.IsNullOrWhiteSpace(request.Reason))
            throw new ArgumentException("A merge requires a reason.", nameof(request));
        if (request.RetiredSecurityId == request.SurvivorSecurityId)
            throw new ArgumentException("A security cannot be merged into itself.", nameof(request));

        return _redirects is PostgresSecurityMasterRedirectStore postgres
            ? await postgres.ExecuteMergeAsync(request.RetiredSecurityId, request.SurvivorSecurityId,
                () => MergeLockedAsync(request, revisionId, survivorVersion, effectiveAt, ct), ct).ConfigureAwait(false)
            : await MergeLockedAsync(request, revisionId, survivorVersion, effectiveAt, ct).ConfigureAwait(false);
    }

    private async Task<MergeSecuritiesResult> MergeLockedAsync(MergeSecuritiesRequest request, Guid? revisionId,
        long? survivorVersion, DateTimeOffset? effectiveAt, CancellationToken ct)
    {
        var retired = await _store.GetProjectionAsync(request.RetiredSecurityId, ct).ConfigureAwait(false)
            ?? throw new InvalidOperationException($"Security '{request.RetiredSecurityId:D}' was not found.");
        var survivor = await _store.GetProjectionAsync(request.SurvivorSecurityId, ct).ConfigureAwait(false)
            ?? throw new InvalidOperationException($"Survivor security '{request.SurvivorSecurityId:D}' was not found.");
        if (!string.Equals(SecurityAssetClassCatalog.Canonicalize(retired.AssetClass),
                SecurityAssetClassCatalog.Canonicalize(survivor.AssetClass), StringComparison.OrdinalIgnoreCase)
            || !string.Equals(retired.Currency, survivor.Currency, StringComparison.OrdinalIgnoreCase))
            throw new SecurityMasterWriteRefusedException("Merge requires the same asset class and currency on both securities.");
        if (retired.Status is not (SecurityStatusDto.Active or SecurityStatusDto.Inactive))
            throw new SecurityMasterWriteRefusedException("The duplicate security has an unsupported status.");
        if (survivor.Status != SecurityStatusDto.Active)
            throw new SecurityMasterWriteRefusedException($"Survivor security '{survivor.SecurityId:D}' is not active; merge into an active security.");
        if (await _redirects.ResolveSurvivorAsync(survivor.SecurityId, ct).ConfigureAwait(false) != survivor.SecurityId)
            throw new SecurityMasterWriteRefusedException($"Survivor security '{survivor.SecurityId:D}' has itself been merged; merge into its survivor instead.");
        if (await _redirects.GetAsync(retired.SecurityId, ct).ConfigureAwait(false) is { } previous)
        {
            if (previous.SurvivorSecurityId != survivor.SecurityId)
                throw new SecurityMasterWriteRefusedException($"Security '{retired.SecurityId:D}' was already merged into '{previous.SurvivorSecurityId:D}'.");
            return new MergeSecuritiesResult(retired.SecurityId, survivor.SecurityId, false, previous.MergedAt);
        }
        if (survivorVersion is not null && survivorVersion != survivor.Version)
            throw new SecurityMasterWriteRefusedException("The survivor changed after review. Stage a fresh proposal.");
        if (retired.Version != request.ExpectedRetiredVersion)
            throw new SecurityMasterWriteRefusedException("The duplicate security version changed. Reload before merging.");

        var mergedAt = effectiveAt ?? DateTimeOffset.UtcNow;
        var deactivated = false;
        if (retired.Status == SecurityStatusDto.Active)
        {
            var retirement = new DeactivateSecurityRequest(
                retired.SecurityId, request.ExpectedRetiredVersion, mergedAt,
                revisionId.HasValue ? SecurityMasterWriteAuthority.WorkbenchSourceSystem : MergeSourceSystem,
                request.Actor, revisionId?.ToString("D") ?? $"merge:{survivor.SecurityId:D}",
                $"MergedInto {survivor.SecurityId:D}: {request.Reason.Trim()}");
            if (revisionId.HasValue && _service is SecurityMasterService canonical)
                await canonical.DeactivateCoreAsync(retirement, revisionId, ct).ConfigureAwait(false);
            else
                await _service.DeactivateAsync(retirement, ct).ConfigureAwait(false);
            deactivated = true;
        }

        await _redirects.AddAsync(
            new SecurityMasterRedirect(retired.SecurityId, survivor.SecurityId, mergedAt, request.Actor, request.Reason.Trim()),
            ct).ConfigureAwait(false);

        _logger.LogInformation(
            "Merged security {RetiredSecurityId} into {SurvivorSecurityId} by {Actor}",
            retired.SecurityId, survivor.SecurityId, request.Actor);
        return new MergeSecuritiesResult(retired.SecurityId, survivor.SecurityId, deactivated, mergedAt);
    }
}
