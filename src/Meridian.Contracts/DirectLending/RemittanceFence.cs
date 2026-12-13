using System.Text.Json;
using Meridian.Contracts.Integrity;

namespace Meridian.Contracts.DirectLending;

/// <summary>
/// Server-issued proof of one open servicing attempt. The command metadata excludes this
/// property from wire binding. A command can consume it only while its entire claim is live.
/// </summary>
public sealed record RemittanceFence(
    Guid OwnerId,
    long Revision,
    Guid AttemptId,
    Guid CommandId,
    Guid LoanId,
    string IntentHash,
    long AggregateVersion,
    int TermsVersion,
    string TermsHash,
    long MappingGeneration,
    string EventType)
{
    public string? RequestHash { get; init; }
    public Guid? LedgerBookId { get; init; }

    /// <summary>Bind the exact typed request to the attempt, independently of event payload defaults.</summary>
    public static string HashRequest<T>(T request) => request switch
    {
        ApplyPrincipalPaymentRequest principal => Sha256Digest.ComputeUtf8(JsonSerializer.Serialize(principal)),
        ApplyMixedPaymentRequest mixed => Sha256Digest.ComputeUtf8(JsonSerializer.Serialize(mixed)),
        AssessFeeRequest fee => Sha256Digest.ComputeUtf8(JsonSerializer.Serialize(fee)),
        ChargePrepaymentPenaltyRequest penalty => Sha256Digest.ComputeUtf8(JsonSerializer.Serialize(penalty)),
        _ => throw new ArgumentException("Unsupported remittance request.", nameof(request))
    };
}
