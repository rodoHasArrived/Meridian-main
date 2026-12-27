using Meridian.Reporting;

namespace Meridian.Ui.Shared.Services;

/// <summary>Tracks the grant for one leased attempt. It never retains a recipient secret.</summary>
internal sealed class ReportingDeliveryGuard(
    ReportingDeliveryJobRecord job,
    IReportingDeliveryStore store,
    IReportingReleaseAuthorizationVerifier releaseVerifier,
    TimeProvider timeProvider)
{
    private ReportingAccessGrantService? _service;
    private ReportingAccessGrantRecord? _grant;

    internal async Task<ReportingReleaseAuthorizationResult?> VerifyAsync(
        ReportingAccessGrantService service, ReportingAccessGrantRecord grant, CancellationToken ct)
    {
        if (job.AccessGrantId != grant.GrantId || job.TenantId != grant.TenantId || job.PackageId != grant.PackageId)
            throw new InvalidDataException("The recipient grant does not belong to this delivery attempt.");
        _service = service;
        _grant = grant;
        var release = await releaseVerifier.VerifyAsync(job.ReleaseAuthorization, ct).ConfigureAwait(false);
        if (release.IsAuthorized && !await service.CanStillDeliverAsync(grant, ct).ConfigureAwait(false))
            release = new ReportingReleaseAuthorizationResult(false, "ACCESS_GRANT_INACTIVE");

        var current = await store.GetAsync(job.JobId, ct).ConfigureAwait(false);
        return current is { State: ReportingDeliveryState.Dispatching }
            && current.Version == job.Version
            && current.LeaseOwner == job.LeaseOwner
            && current.IdempotencyKey == job.IdempotencyKey
            && current.AccessGrantId == job.AccessGrantId
            && current.LeaseExpiresAtUtc == job.LeaseExpiresAtUtc
            && current.LeaseExpiresAtUtc > timeProvider.GetUtcNow()
                ? release
                : null;
    }

    internal async Task RevokeFailedGrantAsync()
    {
        if (_service is null || _grant is null)
            return;
        if (!await _service.RevokeAsync(_grant.GrantId, job.TenantId, "reporting-delivery-dispatcher",
                "The retained delivery attempt failed.", CancellationToken.None).ConfigureAwait(false))
        {
            throw new InvalidOperationException("Delivery failed and its access grant could not be revoked.");
        }
    }
}
