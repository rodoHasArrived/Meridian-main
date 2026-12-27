using Meridian.Contracts.Banking;
using Meridian.Contracts.Integrity;
using Meridian.Contracts.Operations;
using Meridian.Contracts.Plaid;
using Meridian.Infrastructure.Adapters.Plaid;
using Microsoft.Extensions.Logging;

namespace Meridian.Ui.Shared.Services;

/// <summary>
/// Follows a transfer after it was submitted. Everything here reads from Plaid or records what an
/// operator found; nothing here submits, repeats, or cancels a transfer.
/// </summary>
public sealed partial class PlaidWorkstationService
{
    private const int MaximumResolutionReasonLength = 1_000;

    /// <summary>
    /// How long a submission may be in flight before an operator may resolve it. A lost answer is no
    /// different: Plaid may still be creating the transfer when Meridian stops waiting.
    /// </summary>
    private static readonly TimeSpan SubmissionGracePeriod = TimeSpan.FromMinutes(15);

    public async Task<PlaidTransferLifecycleDto?> GetTransferAsync(
        Guid pendingPaymentId,
        Guid entityId,
        PlaidTransferCaller? caller = null,
        CancellationToken ct = default)
    {
        await EnsurePaymentIsAccessibleAsync(pendingPaymentId, entityId, caller, ct).ConfigureAwait(false);
        var records = await _repository.GetTransfersForPaymentAsync(pendingPaymentId, ct).ConfigureAwait(false);
        return records.Count == 0
            ? null
            : BuildLifecycle(pendingPaymentId, records, await _repository.GetLastTransferWebhookAtAsync(ct).ConfigureAwait(false));
    }

    public async Task<PlaidTransferLifecycleDto?> RefreshTransferAsync(
        Guid pendingPaymentId,
        Guid entityId,
        PlaidTransferCaller? caller = null,
        CancellationToken ct = default)
    {
        await EnsurePaymentIsAccessibleAsync(pendingPaymentId, entityId, caller, ct).ConfigureAwait(false);
        var records = await _repository.GetTransfersForPaymentAsync(pendingPaymentId, ct).ConfigureAwait(false);
        if (records.Count == 0)
            return null;

        var submission = FilePlaidConnectionRepository.LatestSubmission(records);
        if (submission is null or { Status: PlaidTransferStatusDto.ConfirmedNotCreated })
            throw new InvalidOperationException("There is no Plaid transfer to read for this payment.");
        // The answer to the submission was lost. Plaid can still name the transfer by its authorization.
        var transferIdUnknown = string.IsNullOrWhiteSpace(submission.TransferId);
        if (transferIdUnknown && string.IsNullOrWhiteSpace(submission.AuthorizationId))
            throw new InvalidOperationException("Meridian has no Plaid transfer or authorization id for this payment. Look the transfer up in the Plaid dashboard and record what you find.");
        if (transferIdUnknown && submission.Status == PlaidTransferStatusDto.Authorized && DateTimeOffset.UtcNow - submission.CreatedAt < SubmissionGracePeriod)
            throw new InvalidOperationException("This transfer may still be in flight. Wait 15 minutes after it was submitted before checking it.");

        // Taken before the call, so a change announced while it runs still asks for another read.
        var observedAt = DateTimeOffset.UtcNow;
        var observed = await ReadTransferAsync(submission, transferIdUnknown ? null : submission.TransferId, ct).ConfigureAwait(false);
        if (TransferMismatch(submission, observed) is { } mismatch)
        {
            throw new InvalidOperationException(
                $"Plaid transfer '{observed.TransferId}' has a different {mismatch} from the transfer this payment authorized, so its status was not recorded.");
        }

        var appended = await _repository.AppendTransferAsync(
            pendingPaymentId,
            current => FilePlaidConnectionRepository.LatestSubmission(current) is { } latest
                && latest.TransferId == submission.TransferId && latest.Status == submission.Status
                && (transferIdUnknown || latest.TransferId == observed.TransferId)
                ? latest with
                {
                    Status = PlaidTransferStatusDto.Created,
                    TransferId = observed.TransferId,
                    Message = $"Plaid reported transfer status '{observed.Status}'.",
                    CreatedAt = observedAt,
                    ProviderStatus = ParseProviderStatus(observed.Status),
                    ProviderStatusText = observed.Status,
                    ProviderStatusObservedAt = observedAt,
                    FailureCode = observed.FailureCode,
                    FailureReason = observed.FailureReason
                }
                : null,
            ct).ConfigureAwait(false);
        if (appended is null)
            throw new InvalidOperationException(RecordChangedMessage);

        return await GetTransferAsync(pendingPaymentId, entityId, caller, ct).ConfigureAwait(false);
    }

    public async Task<PlaidTransferLifecycleDto?> ResolveTransferAsync(
        Guid pendingPaymentId,
        Guid entityId,
        PlaidTransferResolutionRequest request,
        PlaidTransferCaller? caller = null,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (!OperationsOriginGuard.IsHumanOperator(request.ActionOrigin))
            throw OperationsOriginGuard.Refusal("resolve an uncertain bank transfer");

        var reason = request.Reason?.Trim();
        var actor = request.ResolvedBy?.Trim();
        var transferId = string.IsNullOrWhiteSpace(request.TransferId) ? null : request.TransferId.Trim();
        if (string.IsNullOrEmpty(reason) || reason.Length > MaximumResolutionReasonLength)
            throw new ArgumentException($"A resolution needs a reason of at most {MaximumResolutionReasonLength} characters.");
        if (string.IsNullOrEmpty(actor))
            throw new ArgumentException("A resolution needs the operator who made it.");
        if (!Enum.IsDefined(request.Outcome))
            throw new ArgumentException("The resolution outcome must be ConfirmedCreated or ConfirmedNotCreated.");
        var created = request.Outcome == PlaidTransferResolutionOutcomeDto.ConfirmedCreated;
        if (created && transferId is null)
            throw new ArgumentException("Confirming that the transfer exists needs its Plaid transfer id.");
        if (!created && transferId is not null)
            throw new ArgumentException("A transfer that was not created has no Plaid transfer id.");

        await EnsurePaymentIsAccessibleAsync(pendingPaymentId, entityId, caller, ct).ConfigureAwait(false);
        var records = await _repository.GetTransfersForPaymentAsync(pendingPaymentId, ct).ConfigureAwait(false);
        if (records.Count == 0)
            return null;
        var latest = FilePlaidConnectionRepository.LatestSubmission(records)
            ?? throw new InvalidOperationException("This payment has no submitted transfer to resolve.");
        if (ResolutionRefusal(latest, request.Outcome, DateTimeOffset.UtcNow) is { } refusal)
            throw new InvalidOperationException(refusal);
        if (!created && ReleaseRefusal(latest) is { } unprovable)
            throw new InvalidOperationException(unprovable);

        // Plaid is asked before the journal is locked, so a slow answer holds up no other payment.
        var plaidConfirmed = await PlaidConfirmsResolutionAsync(latest, transferId, ct).ConfigureAwait(false);
        var basis = plaidConfirmed ? "Plaid gave the same answer." : "Plaid could not be asked or did not answer clearly.";
        await _repository.AppendTransferAsync(
            pendingPaymentId,
            current =>
            {
                // The finding and Plaid's answer are about this record only.
                if (FilePlaidConnectionRepository.LatestSubmission(current) != latest)
                    throw new InvalidOperationException(RecordChangedMessage);

                var now = DateTimeOffset.UtcNow;
                return latest with
                {
                    Status = created ? PlaidTransferStatusDto.Created : PlaidTransferStatusDto.ConfirmedNotCreated,
                    Message = (created
                        ? "An operator confirmed that Plaid created this transfer. "
                        : "An operator confirmed that Plaid did not create this transfer. ") + basis,
                    TransferId = transferId,
                    CreatedAt = now,
                    Resolution = new PlaidTransferResolutionDto(request.Outcome, reason, actor, now, plaidConfirmed)
                };
            },
            ct).ConfigureAwait(false);

        _logger.LogWarning(
            "Plaid transfer for payment {PendingPaymentId} was resolved as {Outcome}; confirmed by Plaid: {PlaidConfirmed}. The retained resolution names the operator.",
            pendingPaymentId,
            request.Outcome,
            plaidConfirmed);
        return await GetTransferAsync(pendingPaymentId, entityId, caller, ct).ConfigureAwait(false);
    }

    private const string RecordChangedMessage =
        "The transfer record changed while Plaid was being read. Reload it and try again.";

    /// <summary>Reads a submission's transfer by the given id, or by its authorization when no transfer id is known.</summary>
    private async Task<PlaidTransferObservation> ReadTransferAsync(PlaidTransferResult submission, string? transferId, CancellationToken ct)
    {
        // Reading needs the credential the transfer was sent with. The transfer switches are not
        // consulted: turning transfers off must not hide what an earlier transfer did.
        var resolved = await ResolveTransferCredentialsAsync(ct).ConfigureAwait(false);
        if (resolved.Refusal is not null)
            throw new InvalidOperationException(resolved.Refusal);
        var credentials = resolved.Credentials!;
        if (submission.Environment is { } environment && environment != credentials.Environment)
        {
            throw new InvalidOperationException(
                $"This transfer was sent to Plaid {environment}, but the stored credential targets {credentials.Environment}.");
        }
        if (submission.ClientIdDigest is { } sentWith && sentWith != DigestClientId(credentials))
        {
            throw new InvalidOperationException(
                "This transfer was sent with different Plaid credentials, so the stored ones cannot tell whether it exists. Restore the credentials it was sent with and try again.");
        }

        return transferId is null
            ? await _client.GetTransferByAuthorizationAsync(credentials, submission.AuthorizationId!, ct).ConfigureAwait(false)
            : await _client.GetTransferAsync(credentials, transferId, ct).ConfigureAwait(false);
    }

    private static string DigestClientId(PlaidClientCredentials credentials)
        => Sha256Digest.ComputeUtf8(credentials.ClientId.Trim());

    /// <summary>
    /// Asks Plaid about an operator's finding: that <paramref name="transferId"/> is this payment's
    /// transfer or, without an id, that no transfer was created. Returns whether Plaid confirmed it and
    /// refuses a finding Plaid contradicts. When Plaid gives no clear answer, a finding that keeps the
    /// payment blocked is accepted unconfirmed, and one that would release it is refused.
    /// </summary>
    private async Task<bool> PlaidConfirmsResolutionAsync(PlaidTransferResult latest, string? transferId, CancellationToken ct)
    {
        PlaidTransferObservation? observed = null;
        try
        {
            observed = await ReadTransferAsync(latest, transferId, ct).ConfigureAwait(false);
        }
        catch (PlaidTransferNotFoundException)
        {
            // The one answer that says there is no such transfer.
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            _logger.LogWarning(ex, "Plaid gave no clear answer about the transfer for payment {PendingPaymentId}", latest.PendingPaymentId);
            if (transferId is not null)
                return false;
            throw new InvalidOperationException(
                "Plaid did not clearly answer whether it has this transfer, so the finding was not recorded and the payment stays blocked. " +
                (ex is InvalidOperationException ? ex.Message : "Try again when Plaid can be reached."),
                ex);
        }

        if (transferId is null)
        {
            return observed is null
                ? true
                : throw new InvalidOperationException(
                    $"Plaid has transfer '{observed.TransferId}' for this payment, so it was created. Read its status instead.");
        }

        if (observed is null)
            throw new InvalidOperationException($"Plaid has no transfer '{transferId}'. Check the transfer id and try again.");
        return TransferMismatch(latest, observed) is { } mismatch
            ? throw new InvalidOperationException(
                $"Plaid transfer '{transferId}' has a different {mismatch} from the transfer this payment authorized, so the finding was not recorded.")
            : true;
    }

    /// <summary>
    /// Why an operator may not record this finding, or null. What Plaid itself reported is never
    /// overruled; an operator's own earlier finding can be corrected.
    /// </summary>
    private static string? ResolutionRefusal(
        PlaidTransferResult latest,
        PlaidTransferResolutionOutcomeDto outcome,
        DateTimeOffset now)
        => latest.Status switch
        {
            PlaidTransferStatusDto.Authorized or PlaidTransferStatusDto.Uncertain when now - latest.CreatedAt < SubmissionGracePeriod
                => "This transfer may still be in flight. Wait 15 minutes after it was submitted before resolving it.",
            PlaidTransferStatusDto.Authorized or PlaidTransferStatusDto.Uncertain => null,
            PlaidTransferStatusDto.Created when latest.Resolution is { } finding && latest.ProviderStatusObservedAt is null
                && (finding.PlaidConfirmed != true || outcome == PlaidTransferResolutionOutcomeDto.ConfirmedCreated) => null,
            PlaidTransferStatusDto.ConfirmedNotCreated when outcome == PlaidTransferResolutionOutcomeDto.ConfirmedCreated => null,
            PlaidTransferStatusDto.ConfirmedNotCreated => "This transfer is already confirmed as not created.",
            _ => "Plaid has confirmed this transfer, so there is nothing to resolve."
        };

    /// <summary>
    /// Why this record can never show that its transfer was not created, or null when Plaid can be asked.
    /// Without the authorization id there is nothing to ask for, and without the digest a "no such
    /// transfer" may come from a Plaid client other than the one that sent it.
    /// </summary>
    private static string? ReleaseRefusal(PlaidTransferResult latest)
    {
        var missing = string.IsNullOrWhiteSpace(latest.AuthorizationId) ? "the Plaid authorization id"
            : string.IsNullOrWhiteSpace(latest.ClientIdDigest) ? "which Plaid credentials sent it"
            : null;
        return missing is null
            ? null
            : $"The record of this transfer lacks {missing}, so Plaid cannot confirm that it was not created and the payment stays blocked. " +
              "Look the transfer up in the Plaid dashboard of the account whose credentials sent it; another account does not show it. " +
              "Only if you are sure it is not there, approve a new payment to send the money.";
    }

    private async Task EnsurePaymentIsAccessibleAsync(Guid pendingPaymentId, Guid entityId, PlaidTransferCaller? caller, CancellationToken ct)
    {
        if (_bankingService is null)
            throw new InvalidOperationException("Banking service is not registered; the payment cannot be verified.");
        var payment = await _bankingService.GetPaymentAsync(pendingPaymentId, ct).ConfigureAwait(false);
        if (payment is null || payment.EntityId != entityId || IsBoundElsewhere(payment, caller))
            throw new KeyNotFoundException("The payment was not found for this entity.");
    }

    /// <summary>
    /// True unless the payment records exactly the caller's tenant and company. A payment that records
    /// none is refused to a caller that has one, and is allowed only where the caller has none either.
    /// </summary>
    private static bool IsBoundElsewhere(PendingPaymentDto payment, PlaidTransferCaller? caller)
    {
        static bool Differs(string? owner, string? actual)
            => !string.Equals(owner?.Trim() ?? string.Empty, actual?.Trim() ?? string.Empty, StringComparison.OrdinalIgnoreCase);

        return Differs(payment.TenantId, caller?.TenantId) || Differs(payment.CompanyId, caller?.CompanyId);
    }

    /// <summary>Names the first approved term the observed transfer contradicts; a term either side lacks is not compared.</summary>
    private static string? TransferMismatch(PlaidTransferResult submission, PlaidTransferObservation observed)
    {
        static bool Differs(string? expected, string? actual)
            => expected is not null && actual is not null && !string.Equals(expected, actual, StringComparison.Ordinal);

        return Differs(submission.AuthorizationId, observed.AuthorizationId) ? "authorization"
            : Differs(submission.PlaidAccountId, observed.PlaidAccountId) ? "bank account"
            : Differs(submission.Direction, observed.Direction) ? "direction"
            // Plaid was sent the retained amount in whole cents, rounded the way it was formatted.
            : submission.Amount is { } amount && observed.Amount is { } reported
                && decimal.Round(amount, 2, MidpointRounding.AwayFromZero) != reported ? "amount"
            : null;
    }

    private static PlaidTransferProviderStatusDto ParseProviderStatus(string status)
        => status switch
        {
            "pending" => PlaidTransferProviderStatusDto.Pending,
            "posted" => PlaidTransferProviderStatusDto.Posted,
            "settled" => PlaidTransferProviderStatusDto.Settled,
            "funds_available" => PlaidTransferProviderStatusDto.FundsAvailable,
            "returned" => PlaidTransferProviderStatusDto.Returned,
            "failed" => PlaidTransferProviderStatusDto.Failed,
            "cancelled" => PlaidTransferProviderStatusDto.Cancelled,
            _ => PlaidTransferProviderStatusDto.Unknown
        };

    private static PlaidTransferLifecycleDto BuildLifecycle(
        Guid pendingPaymentId,
        IReadOnlyList<PlaidTransferResult> records,
        DateTimeOffset? lastWebhookAt)
    {
        var submission = FilePlaidConnectionRepository.LatestSubmission(records);
        var current = submission ?? records[^1];
        var state = (current.Status, current.ProviderStatus) switch
        {
            (PlaidTransferStatusDto.Authorized, _) => PlaidTransferStateDto.Submitting,
            (PlaidTransferStatusDto.Uncertain, _) => PlaidTransferStateDto.Uncertain,
            (PlaidTransferStatusDto.ConfirmedNotCreated, _) => PlaidTransferStateDto.ConfirmedNotCreated,
            (PlaidTransferStatusDto.Created, null) => PlaidTransferStateDto.Created,
            (PlaidTransferStatusDto.Created, PlaidTransferProviderStatusDto.Pending) => PlaidTransferStateDto.Pending,
            (PlaidTransferStatusDto.Created, PlaidTransferProviderStatusDto.Posted) => PlaidTransferStateDto.Posted,
            (PlaidTransferStatusDto.Created, PlaidTransferProviderStatusDto.Settled) => PlaidTransferStateDto.Settled,
            (PlaidTransferStatusDto.Created, PlaidTransferProviderStatusDto.FundsAvailable) => PlaidTransferStateDto.FundsAvailable,
            (PlaidTransferStatusDto.Created, PlaidTransferProviderStatusDto.Returned) => PlaidTransferStateDto.Returned,
            (PlaidTransferStatusDto.Created, PlaidTransferProviderStatusDto.Failed) => PlaidTransferStateDto.Failed,
            (PlaidTransferStatusDto.Created, PlaidTransferProviderStatusDto.Cancelled) => PlaidTransferStateDto.Cancelled,
            (PlaidTransferStatusDto.Created, _) => PlaidTransferStateDto.UnknownProviderStatus,
            _ => PlaidTransferStateDto.Rejected
        };
        var ended = state is PlaidTransferStateDto.Returned or PlaidTransferStateDto.Failed or PlaidTransferStateDto.Cancelled;
        return new PlaidTransferLifecycleDto(
            pendingPaymentId,
            state,
            Summarize(state, current.ProviderStatusText),
            current.ProviderStatusText,
            current.ProviderStatusObservedAt,
            current.FailureCode,
            current.FailureReason,
            current.TransferId,
            current.AuthorizationId,
            current.ItemId,
            current.PlaidAccountId,
            current.Direction,
            current.Amount,
            current.Currency,
            current.Environment,
            RefreshNeeded: current.Status == PlaidTransferStatusDto.Created && !ended
                && (current.ProviderStatusObservedAt is not { } observedAt || lastWebhookAt > observedAt),
            RequiresResolution: state is PlaidTransferStateDto.Uncertain or PlaidTransferStateDto.Submitting,
            BlocksFurtherTransfers: FilePlaidConnectionRepository.BlocksFurtherTransfers(records),
            lastWebhookAt,
            current.Resolution,
            records);
    }

    private static string Summarize(PlaidTransferStateDto state, string? providerStatus)
        => state switch
        {
            PlaidTransferStateDto.Rejected => "Plaid did not authorize the transfer. Nothing was sent.",
            PlaidTransferStateDto.Submitting => "The transfer was being submitted and no outcome was recorded. Check Plaid and record what you find.",
            PlaidTransferStateDto.Uncertain => "Plaid may or may not have created this transfer. Read its status; if Plaid does not find it, check Plaid and record what you find.",
            PlaidTransferStateDto.Created => "The transfer exists. Plaid's status for it has not been read.",
            PlaidTransferStateDto.Pending => "Plaid has the transfer and has not sent it to the bank network.",
            PlaidTransferStateDto.Posted => "Plaid sent the transfer to the bank network. It has not settled.",
            PlaidTransferStateDto.Settled => "The transfer settled. The bank can still return it.",
            PlaidTransferStateDto.FundsAvailable => "The transfer settled and Plaid reports the funds as available.",
            PlaidTransferStateDto.Returned => "The bank returned the transfer. This payment stays blocked; approve a new payment to send the money again.",
            PlaidTransferStateDto.Failed => "The transfer failed. This payment stays blocked; approve a new payment to send the money again.",
            PlaidTransferStateDto.Cancelled => "The transfer was cancelled. This payment stays blocked; approve a new payment to send the money again.",
            PlaidTransferStateDto.ConfirmedNotCreated => "An operator confirmed Plaid did not create the transfer. The payment can be used again.",
            _ => $"Plaid reported '{providerStatus}', which Meridian does not recognise."
        };
}
