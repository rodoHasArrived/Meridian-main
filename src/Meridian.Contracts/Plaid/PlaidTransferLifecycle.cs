using System.Text.Json.Serialization;
using Meridian.Contracts.Workstation;

namespace Meridian.Contracts.Plaid;

/// <summary>
/// Plaid's documented transfer statuses. A status Meridian does not recognise is <see cref="Unknown"/>
/// and its exact text is kept beside it; it is never mapped to the nearest known value.
/// </summary>
[JsonConverter(typeof(JsonStringEnumConverter<PlaidTransferProviderStatusDto>))]
public enum PlaidTransferProviderStatusDto
{
    Unknown = 0,
    Pending = 1,
    Posted = 2,
    Settled = 3,
    FundsAvailable = 4,
    Returned = 5,
    Failed = 6,
    Cancelled = 7
}

/// <summary>What an operator established about a transfer whose creation Meridian could not confirm.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<PlaidTransferResolutionOutcomeDto>))]
public enum PlaidTransferResolutionOutcomeDto
{
    /// <summary>Plaid did create the transfer. The payment stays blocked for any other transfer.</summary>
    ConfirmedCreated = 1,

    /// <summary>Plaid has no such transfer. Only this outcome releases the payment.</summary>
    ConfirmedNotCreated = 2
}

/// <summary>Where the latest transfer attempt for a payment stands, in one value.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<PlaidTransferStateDto>))]
public enum PlaidTransferStateDto
{
    /// <summary>Plaid declined the authorization; nothing was sent.</summary>
    Rejected = 1,

    /// <summary>Submission began and no outcome was retained.</summary>
    Submitting = 2,

    /// <summary>The outcome is unknown until an operator resolves it.</summary>
    Uncertain = 3,

    /// <summary>The transfer exists, and Plaid's status for it has not been read.</summary>
    Created = 4,
    Pending = 5,
    Posted = 6,
    Settled = 7,
    FundsAvailable = 8,
    Returned = 9,
    Failed = 10,
    Cancelled = 11,

    /// <summary>Plaid reported a status Meridian does not recognise.</summary>
    UnknownProviderStatus = 12,

    /// <summary>An operator confirmed Plaid never created it; the payment may be used again.</summary>
    ConfirmedNotCreated = 13
}

/// <summary>One read of a transfer from Plaid <c>/transfer/get</c>, with the status text unmodified.</summary>
public sealed record PlaidTransferObservation(
    string TransferId,
    string Status,
    string? AuthorizationId = null,
    string? PlaidAccountId = null,
    string? Direction = null,
    decimal? Amount = null,
    string? FailureCode = null,
    string? FailureReason = null);

/// <summary>
/// Plaid answered that it holds no transfer for the id it was asked for. Any other failure to read a
/// transfer proves nothing about whether the transfer exists and is never reported as this.
/// </summary>
public sealed class PlaidTransferNotFoundException()
    : HttpRequestException("Plaid has no such transfer.", null, System.Net.HttpStatusCode.NotFound);

/// <summary>The signed-in caller's tenant and company, as the server resolved them; never read from a request body.</summary>
public sealed record PlaidTransferCaller(string? TenantId, string? CompanyId);

/// <summary>An operator's retained finding about an uncertain transfer.</summary>
public sealed record PlaidTransferResolutionDto(
    PlaidTransferResolutionOutcomeDto Outcome,
    string Reason,
    string ResolvedBy,
    DateTimeOffset ResolvedAt,
    /// <summary>
    /// True when Plaid itself confirmed the finding. False when it rests on the operator alone, because
    /// Plaid could not be asked or did not answer clearly. Null on findings retained before this was recorded.
    /// </summary>
    bool? PlaidConfirmed = null);

/// <summary>Request to resolve an uncertain transfer. The server supplies the operator.</summary>
public sealed record PlaidTransferResolutionRequest(
    PlaidTransferResolutionOutcomeDto Outcome,
    string Reason,
    /// <summary>Plaid transfer id; required for ConfirmedCreated and refused for ConfirmedNotCreated.</summary>
    string? TransferId = null,
    string? ResolvedBy = null,
    OperationsActionOriginDto ActionOrigin = OperationsActionOriginDto.HumanOperator);

/// <summary>The retained state of a payment's bank transfer, with everything it was derived from.</summary>
public sealed record PlaidTransferLifecycleDto(
    Guid PendingPaymentId,
    PlaidTransferStateDto State,
    string Summary,
    /// <summary>Plaid's own status text, unmodified; null when it has never been read.</summary>
    string? ProviderStatusText,
    DateTimeOffset? ProviderStatusObservedAt,
    string? FailureCode,
    string? FailureReason,
    string? TransferId,
    string? AuthorizationId,
    string? ItemId,
    string? PlaidAccountId,
    string? Direction,
    decimal? Amount,
    string? Currency,
    PlaidEnvironmentDto? Environment,
    /// <summary>
    /// True when the transfer may have moved on since it was last read: it was never read, or Plaid
    /// has since announced transfer changes. Plaid's announcement does not name the transfer.
    /// </summary>
    bool RefreshNeeded,
    bool RequiresResolution,
    /// <summary>False only when another transfer may be requested for this payment.</summary>
    bool BlocksFurtherTransfers,
    DateTimeOffset? LastTransferWebhookAt,
    PlaidTransferResolutionDto? Resolution,
    /// <summary>Every retained record for the payment, oldest first.</summary>
    IReadOnlyList<PlaidTransferResult> History);
