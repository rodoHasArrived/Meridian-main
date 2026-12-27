using System.Data.Common;
using System.Security.Cryptography;
using Meridian.Reporting;
using static Meridian.Ui.Shared.Services.ReportingDeliveryReceiptPolicy;

namespace Meridian.Ui.Shared.Services;

/// <summary>
/// A transport that awaits preparation must recheck its authority immediately before sending.
/// A null verification means the lease was lost and this worker must leave the attempt untouched.
/// </summary>
internal interface IPreparedReportingDeliveryTransport
{
    Task<ReportingDeliveryTransportResult?> DeliverWhileAuthorizedAsync(
        ReportingDeliveryTransportRequest request,
        ReportingDeliveryGuard guard,
        CancellationToken ct);
}

/// <summary>Claims due jobs, rechecks release authorization and durably records the outcome of each attempt.</summary>
internal sealed class ReportingDeliveryAttempts(
    IReportingDeliveryStore store,
    IReportingReleaseAuthorizationVerifier releaseVerifier,
    IReadOnlyDictionary<string, IReportingDeliveryTransport> transports,
    TimeProvider timeProvider,
    ReportingDeliveryDispatcherOptions options)
{
    internal async Task<IReadOnlyList<ReportingDeliveryJobRecord>> DispatchDueAsync(
        string leaseOwner,
        CancellationToken ct = default)
    {
        var normalizedLeaseOwner = NormalizeRequired(leaseOwner, nameof(leaseOwner));
        var claimed = await store.ClaimDueAsync(
            timeProvider.GetUtcNow(),
            normalizedLeaseOwner,
            options.LeaseDuration,
            options.BatchSize,
            ct).ConfigureAwait(false);
        var results = new List<ReportingDeliveryJobRecord>(claimed.Count);
        foreach (var job in claimed)
        {
            ct.ThrowIfCancellationRequested();
            if (job.State != ReportingDeliveryState.Dispatching
                || !string.Equals(job.LeaseOwner, normalizedLeaseOwner, StringComparison.Ordinal)
                || job.LeaseExpiresAtUtc is null)
            {
                throw new InvalidOperationException("Delivery store returned a job without an active matching dispatch lease.");
            }

            // A previous item in the same batch may have consumed this lease.
            if (job.LeaseExpiresAtUtc <= timeProvider.GetUtcNow())
                continue;
            var committed = await DispatchClaimedAsync(job, ct).ConfigureAwait(false);
            if (committed is not null)
                results.Add(committed);
        }

        return results;
    }

    private async Task<ReportingDeliveryJobRecord?> DispatchClaimedAsync(
        ReportingDeliveryJobRecord job,
        CancellationToken ct)
    {
        ReportingDeliveryTransportResult result;
        ReportingDeliveryGuard? guard = null;
        var release = await releaseVerifier
            .VerifyAsync(job.ReleaseAuthorization, ct)
            .ConfigureAwait(false);
        if (job.LeaseExpiresAtUtc <= timeProvider.GetUtcNow())
            return null;
        if (!release.IsAuthorized)
        {
            result = ReleaseDenied(release);
        }
        else if (!transports.TryGetValue(job.TransportId, out var transport))
        {
            result = ReportingDeliveryTransportResult.PermanentFailure(
                "MISSING_TRANSPORT",
                $"No reporting delivery transport is registered for '{job.TransportId}'.");
        }
        else
        {
            try
            {
                var transportRequest = new ReportingDeliveryTransportRequest(
                    job.JobId,
                    job.TenantId,
                    job.PackageId,
                    job.DistributionId,
                    job.IdempotencyKey,
                    ResolveProviderAttemptNumber(job),
                    job.ReleaseAuthorization,
                    job.Payload);
                if (transport is IReportingDeliveryAttemptBindingProvider bindingProvider)
                {
                    job = await BindAttemptAccessGrantAsync(
                            job,
                            bindingProvider.ResolveAccessGrantId(transportRequest),
                            ct)
                        .ConfigureAwait(false);
                }

                if (job.LeaseExpiresAtUtc <= timeProvider.GetUtcNow())
                    return null;
                if (transport is IPreparedReportingDeliveryTransport prepared)
                {
                    guard = new ReportingDeliveryGuard(job, store, releaseVerifier, timeProvider);
                    var outcome = await prepared.DeliverWhileAuthorizedAsync(transportRequest, guard, ct).ConfigureAwait(false);
                    if (outcome is null)
                        return null;
                    result = outcome;
                }
                else
                {
                    result = await transport.DeliverAsync(transportRequest, ct).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                result = IsTransient(ex)
                    ? transport is IReportingDeliveryAttemptBindingProvider
                      && job.AccessGrantId is not null
                        ? new ReportingDeliveryTransportResult(
                            ReportingDeliveryTransportOutcome.TransientFailure,
                            "RELAY_OUTCOME_UNKNOWN",
                            $"Bound relay attempt failed with transient error type {ex.GetType().Name}; the same provider attempt will be replayed.",
                            AccessGrantId: job.AccessGrantId)
                        : ReportingDeliveryTransportResult.TransientFailure(
                            "TRANSPORT_EXCEPTION",
                            $"Transport failed with transient error type {ex.GetType().Name}.")
                    : ReportingDeliveryTransportResult.PermanentFailure(
                        "TRANSPORT_REJECTED",
                        $"Transport rejected the attempt with error type {ex.GetType().Name}.");
            }
        }

        var updated = ProjectTransportResult(job, result);
        var commitCancellationToken = ct.IsCancellationRequested ? CancellationToken.None : ct;
        if (!await store.TryUpdateAsync(job.JobId, job.Version, updated, commitCancellationToken).ConfigureAwait(false))
        {
            var reconciled = await TryResolveReceiptRaceAsync(job, result, commitCancellationToken)
                .ConfigureAwait(false);
            if (reconciled is not null)
            {
                return reconciled;
            }

            if (job.LeaseExpiresAtUtc <= timeProvider.GetUtcNow())
                return null;
            throw new InvalidOperationException("Delivery result could not be committed against the active lease version.");
        }

        // Only the version winner can revoke the shared deterministic credential.
        // If cleanup is interrupted, the durable failure receipt blocks recipient access.
        if (updated.State == ReportingDeliveryState.Failed && guard is not null)
            await guard.RevokeFailedGrantAsync().ConfigureAwait(false);
        return updated;
    }

    internal static ReportingDeliveryTransportResult ReleaseDenied(ReportingReleaseAuthorizationResult release) =>
        ReportingDeliveryTransportResult.PermanentFailure(
            $"RELEASE_{NormalizeErrorCode(release.Code)}",
            "The governed release authorization could not be verified immediately before dispatch.");

    private async Task<ReportingDeliveryJobRecord> BindAttemptAccessGrantAsync(
        ReportingDeliveryJobRecord job,
        string accessGrantId,
        CancellationToken ct)
    {
        var normalizedGrantId = NormalizeIdentifier(accessGrantId)
                                ?? throw new InvalidDataException(
                                    "Delivery transport returned an invalid deterministic access grant id.");
        if (job.AccessGrantId is not null)
        {
            if (!string.Equals(job.AccessGrantId, normalizedGrantId, StringComparison.Ordinal))
            {
                throw new InvalidDataException(
                    "Delivery transport attempted to replace the immutable attempt access grant binding.");
            }

            return job;
        }

        var bound = job with
        {
            AccessGrantId = normalizedGrantId,
            UpdatedAtUtc = timeProvider.GetUtcNow(),
            Version = job.Version + 1
        };
        if (!await store.TryUpdateAsync(job.JobId, job.Version, bound, ct).ConfigureAwait(false))
        {
            throw new InvalidOperationException(
                "Delivery attempt access grant could not be bound before provider dispatch.");
        }

        return bound;
    }

    private async Task<ReportingDeliveryJobRecord?> TryResolveReceiptRaceAsync(
        ReportingDeliveryJobRecord claimed,
        ReportingDeliveryTransportResult result,
        CancellationToken ct)
    {
        var retained = await store.GetAsync(claimed.JobId, ct).ConfigureAwait(false);
        if (retained is null
            || retained.Version <= claimed.Version
            || retained.State is not (
                ReportingDeliveryState.Sent
                or ReportingDeliveryState.Delivered
                or ReportingDeliveryState.Failed)
            || retained.LeaseOwner is not null
            || retained.LeaseExpiresAtUtc is not null)
        {
            return null;
        }

        var providerMessageId = NormalizeIdentifier(result.ProviderMessageId);
        if (providerMessageId is null
            || !string.Equals(retained.ProviderMessageId, providerMessageId, StringComparison.Ordinal)
            || !string.Equals(
                retained.AccessGrantId,
                result.AccessGrantId ?? claimed.AccessGrantId,
                StringComparison.Ordinal))
        {
            return null;
        }

        return retained;
    }

    private ReportingDeliveryJobRecord ProjectTransportResult(
        ReportingDeliveryJobRecord job,
        ReportingDeliveryTransportResult result)
    {
        var now = timeProvider.GetUtcNow();
        var attemptCount = job.AttemptCount + 1;
        result = NormalizeTransportResult(result);
        var safeCode = NormalizeErrorCode(result.Code);
        var normalizedResult = result with
        {
            Code = safeCode,
            Detail = NormalizePersistedDetail(result.Detail),
            ProviderMessageId = NormalizeIdentifier(result.ProviderMessageId),
            AccessGrantId = NormalizeIdentifier(result.AccessGrantId)
        };
        var receipt = NormalizeReceipt(
            result.Receipt ?? BuildAttemptReceipt(job, normalizedResult, now, attemptCount));
        if (receipt.Kind == ReportingDeliveryReceiptKind.Downloaded)
        {
            throw new InvalidOperationException(
                "Delivery transports cannot create Downloaded receipts; use the atomic access-grant consumption boundary.");
        }

        var receipts = job.Receipts.Any(item => string.Equals(item.ReceiptId, receipt.ReceiptId, StringComparison.Ordinal))
                ? job.Receipts
                : job.Receipts.Append(receipt).ToArray();
        var state = result.Outcome switch
        {
            ReportingDeliveryTransportOutcome.Sent => ReportingDeliveryState.Sent,
            ReportingDeliveryTransportOutcome.Delivered => ReportingDeliveryState.Delivered,
            ReportingDeliveryTransportOutcome.PermanentFailure => ReportingDeliveryState.Failed,
            ReportingDeliveryTransportOutcome.TransientFailure when attemptCount < job.MaxAttempts => ReportingDeliveryState.RetryScheduled,
            ReportingDeliveryTransportOutcome.TransientFailure
                when normalizedResult.AccessGrantId is not null
                     && IsProviderOutcomeUnknownCode(safeCode) => ReportingDeliveryState.Blocked,
            ReportingDeliveryTransportOutcome.TransientFailure => ReportingDeliveryState.Failed,
            _ => ReportingDeliveryState.Blocked
        };
        var failed = normalizedResult.Outcome is ReportingDeliveryTransportOutcome.TransientFailure or ReportingDeliveryTransportOutcome.PermanentFailure;
        var safeDetail = normalizedResult.Detail;
        return job with
        {
            State = state,
            AttemptCount = attemptCount,
            UpdatedAtUtc = now,
            NextAttemptAtUtc = state == ReportingDeliveryState.RetryScheduled
                ? now.Add(ComputeRetryDelay(attemptCount))
                : null,
            LeaseOwner = null,
            LeaseExpiresAtUtc = null,
            LastErrorCode = failed ? safeCode : null,
            LastError = failed ? safeDetail : null,
            ProviderMessageId = normalizedResult.ProviderMessageId ?? job.ProviderMessageId,
            AccessGrantId = normalizedResult.AccessGrantId ?? job.AccessGrantId,
            Receipts = receipts,
            Version = job.Version + 1
        };
    }

    private TimeSpan ComputeRetryDelay(int attemptCount)
    {
        var exponent = Math.Clamp(attemptCount - 1, 0, 30);
        var multiplier = 1L << exponent;
        var requestedTicks = options.BaseRetryDelay.Ticks > long.MaxValue / multiplier
            ? long.MaxValue
            : options.BaseRetryDelay.Ticks * multiplier;
        return TimeSpan.FromTicks(Math.Min(requestedTicks, options.MaximumRetryDelay.Ticks));
    }

    private static ReportingDeliveryReceipt BuildAttemptReceipt(
        ReportingDeliveryJobRecord job,
        ReportingDeliveryTransportResult result,
        DateTimeOffset occurredAtUtc,
        int attemptCount)
    {
        var kind = result.Outcome switch
        {
            ReportingDeliveryTransportOutcome.Sent => ReportingDeliveryReceiptKind.Sent,
            ReportingDeliveryTransportOutcome.Delivered => ReportingDeliveryReceiptKind.Delivered,
            _ => ReportingDeliveryReceiptKind.Failed
        };
        var receiptId = SecurePortalReportingDeliveryTransport.BuildStableReference(
            $"delivery-attempt-{attemptCount}",
            $"{job.IdempotencyKey}:{result.Code}:{(int)result.Outcome}");
        return new ReportingDeliveryReceipt(
            receiptId,
            kind,
            occurredAtUtc,
            job.TransportId,
            result.ProviderMessageId,
            EvidenceReference: job.ReleaseAuthorization.ReceiptId,
            Detail: result.Outcome is ReportingDeliveryTransportOutcome.TransientFailure
                or ReportingDeliveryTransportOutcome.PermanentFailure
                ? $"{result.Code}: {NormalizePersistedDetail(result.Detail) ?? "no provider detail"}"
                : result.Code);
    }

    private static bool IsTransient(Exception exception) =>
        exception is DbException
            or TimeoutException
            or TaskCanceledException
            or HttpRequestException
            or IOException;

    private static int ResolveProviderAttemptNumber(ReportingDeliveryJobRecord job) =>
        checked(1 + job.Receipts.Count(static receipt =>
            receipt.Kind == ReportingDeliveryReceiptKind.Failed
            && !IsStableProviderReplayReceipt(receipt)));

    private static bool IsStableProviderReplayReceipt(ReportingDeliveryReceipt receipt) =>
        receipt.Detail?.StartsWith("RELAY_OUTCOME_UNKNOWN:", StringComparison.Ordinal) == true
        || receipt.Detail?.StartsWith("TRANSPORT_CANCELLED:", StringComparison.Ordinal) == true;
}
