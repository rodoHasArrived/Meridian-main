using System.Security.Cryptography;
using Meridian.Reporting;

namespace Meridian.Ui.Shared.Services;

/// <summary>Validates and normalizes transport outcomes and independently received provider receipts.</summary>
internal static class ReportingDeliveryReceiptPolicy
{
    internal static ReportingDeliveryState ApplyReceiptState(
        ReportingDeliveryJobRecord job,
        ReportingDeliveryReceiptKind receiptKind) =>
        job.State switch
        {
            ReportingDeliveryState.Delivered => ReportingDeliveryState.Delivered,
            ReportingDeliveryState.Failed => ReportingDeliveryState.Failed,
            ReportingDeliveryState.Blocked when !IsAwaitingProviderOutcome(job) => ReportingDeliveryState.Blocked,
            _ => receiptKind switch
            {
                ReportingDeliveryReceiptKind.Delivered or
                ReportingDeliveryReceiptKind.Accessed or
                ReportingDeliveryReceiptKind.Downloaded => ReportingDeliveryState.Delivered,
                ReportingDeliveryReceiptKind.Bounced or
                ReportingDeliveryReceiptKind.Rejected or
                ReportingDeliveryReceiptKind.Failed => ReportingDeliveryState.Failed,
                _ => ReportingDeliveryState.Sent
            }
        };

    private static bool IsAwaitingProviderOutcome(ReportingDeliveryJobRecord job) =>
        job.State == ReportingDeliveryState.Blocked
        && job.AccessGrantId is not null
        && job.ProviderMessageId is null
        && IsProviderOutcomeUnknownCode(job.LastErrorCode);

    internal static bool IsProviderOutcomeUnknownCode(string? code) =>
        string.Equals(code, "RELAY_OUTCOME_UNKNOWN", StringComparison.Ordinal)
        || string.Equals(code, "TRANSPORT_CANCELLED", StringComparison.Ordinal);

    internal static string NormalizeRequired(string value, string parameterName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(value, parameterName);
        return value.Trim();
    }

    internal static string NormalizeErrorCode(string? code)
    {
        var normalized = new string((code ?? "UNVERIFIED")
            .Trim()
            .ToUpperInvariant()
            .Select(static character => char.IsLetterOrDigit(character) ? character : '_')
            .Take(64)
            .ToArray());
        return string.IsNullOrWhiteSpace(normalized) ? "UNVERIFIED" : normalized;
    }

    internal static string? NormalizePersistedDetail(string? detail)
    {
        var normalized = detail?.Trim();
        if (string.IsNullOrWhiteSpace(normalized))
        {
            return null;
        }

        if (normalized.Contains("token=", StringComparison.OrdinalIgnoreCase)
            || normalized.Contains("#token", StringComparison.OrdinalIgnoreCase)
            || normalized.Contains("bearer ", StringComparison.OrdinalIgnoreCase))
        {
            return "Transport detail was suppressed because it contained credential-shaped material.";
        }

        return normalized.Length <= 4_096 ? normalized : normalized[..4_096];
    }

    internal static ReportingDeliveryReceipt NormalizeReceipt(ReportingDeliveryReceipt receipt) =>
        receipt with
        {
            ReceiptId = NormalizeRequired(receipt.ReceiptId, nameof(receipt.ReceiptId)),
            TransportId = NormalizeRequired(receipt.TransportId, nameof(receipt.TransportId)),
            ProviderReference = NormalizeProviderReference(receipt.ProviderReference),
            EvidenceReference = NormalizePersistedDetail(receipt.EvidenceReference),
            Detail = NormalizePersistedDetail(receipt.Detail)
        };

    internal static ReportingDeliveryTransportResult NormalizeTransportResult(
        ReportingDeliveryTransportResult result)
    {
        if (!TryNormalizeIdentifier(
                result.ProviderMessageId,
                ReportingDistributionValueLimits.ProviderMessageIdLength,
                out var providerMessageId)
            || !TryNormalizeIdentifier(result.AccessGrantId, 256, out var accessGrantId)
            || result.Receipt is { } receipt
            && !TryNormalizeIdentifier(
                receipt.ProviderReference,
                ReportingDistributionValueLimits.ProviderMessageIdLength,
                out _))
        {
            return ReportingDeliveryTransportResult.PermanentFailure(
                "TRANSPORT_IDENTIFIER_INVALID",
                $"Transport identifiers cannot exceed {ReportingDistributionValueLimits.ProviderMessageIdLength} characters or contain credential-shaped material.");
        }

        return result with
        {
            ProviderMessageId = providerMessageId,
            AccessGrantId = accessGrantId
        };
    }

    private static string? NormalizeProviderReference(string? value)
    {
        if (!TryNormalizeIdentifier(
                value,
                ReportingDistributionValueLimits.ProviderMessageIdLength,
                out var normalized))
        {
            throw new ArgumentException(
                $"Provider references cannot exceed {ReportingDistributionValueLimits.ProviderMessageIdLength} characters or contain credential-shaped material.",
                nameof(value));
        }

        return normalized;
    }

    internal static string? NormalizeIdentifier(string? value)
    {
        _ = TryNormalizeIdentifier(value, 256, out var normalized);
        return normalized;
    }

    private static bool TryNormalizeIdentifier(
        string? value,
        int maximumLength,
        out string? normalized)
    {
        normalized = value?.Trim();
        if (string.IsNullOrWhiteSpace(normalized))
        {
            normalized = null;
            return true;
        }

        if (normalized.Length > maximumLength
            || normalized.Contains("token=", StringComparison.OrdinalIgnoreCase)
            || normalized.Contains("#token", StringComparison.OrdinalIgnoreCase)
            || normalized.Contains("bearer ", StringComparison.OrdinalIgnoreCase))
        {
            normalized = null;
            return false;
        }

        return true;
    }

    internal static bool ReceiptEquals(
        ReportingDeliveryReceipt left,
        ReportingDeliveryReceipt right) =>
        left.Kind == right.Kind
        && left.OccurredAtUtc.Equals(right.OccurredAtUtc)
        && string.Equals(left.TransportId, right.TransportId, StringComparison.OrdinalIgnoreCase)
        && string.Equals(left.ProviderReference, right.ProviderReference, StringComparison.Ordinal)
        && string.Equals(left.EvidenceReference, right.EvidenceReference, StringComparison.Ordinal)
        && string.Equals(left.Detail, right.Detail, StringComparison.Ordinal);
}
