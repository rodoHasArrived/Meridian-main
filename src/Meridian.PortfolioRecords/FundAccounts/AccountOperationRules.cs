using Meridian.Contracts.FundStructure;
using static Meridian.Contracts.Text.TextPrimitives;

namespace Meridian.PortfolioRecords.FundAccounts;

/// <summary>
/// Reports an account operation rejected by operational-status policy, including whether backfill was attempted.
/// </summary>
public sealed class AccountStatusPolicyException : InvalidOperationException
{
    public AccountStatusPolicyException(AccountOperationalStatusDto status, string operation, bool backfillAttempted)
        : base($"Operation '{operation}' is not allowed while account status is '{status}'.")
    {
        Status = status;
        Operation = operation;
        BackfillAttempted = backfillAttempted;
    }

    public AccountOperationalStatusDto Status { get; }
    public string Operation { get; }
    public bool BackfillAttempted { get; }
}

internal static class AccountOperationRules
{
    internal static AccountSyncHistoryEntryDto CreateSyncHistory(
        RecordAccountSyncHistoryRequest request, string capability, DateTimeOffset now)
    {
        var failureKind = request.Status == AccountSyncStatusDto.Failed
            ? request.FailureKind == AccountSyncFailureKindDto.None ? AccountSyncFailureKindDto.Unknown : request.FailureKind
            : AccountSyncFailureKindDto.None;
        var warnings = (request.Warnings ?? Array.Empty<string>())
            .Where(static warning => !string.IsNullOrWhiteSpace(warning))
            .Select(static warning => warning.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();

        return new AccountSyncHistoryEntryDto(
            Guid.NewGuid(), request.AccountId, capability, request.Status, request.ProviderLinkStatus,
            NormalizeOptional(request.ProviderId), NormalizeOptional(request.ExternalAccountId),
            request.AttemptedAt ?? now,
            request.CompletedAt ?? (request.Status == AccountSyncStatusDto.Pending ? null : now),
            request.FreshUntil, failureKind, NormalizeOptional(request.FailureMessage),
            NormalizeOptional(request.CorrelationId), NormalizeOptional(request.RequestedBy),
            NormalizeOptional(request.RawEvidencePath), NormalizeOptional(request.ProjectionEvidencePath),
            Math.Max(0, request.SecurityMissingCount), warnings);
    }

    internal static MarginSnapshotDto CreateMarginSnapshot(
        RecordMarginSnapshotRequest request, string currency, Guid snapshotId, DateTimeOffset now)
    {
        var requirements = (request.Requirements ?? Array.Empty<MarginRequirementDto>())
            .Select(static requirement => requirement with
            {
                SecurityId = NormalizeOptional(requirement.SecurityId),
                Symbol = NormalizeOptional(requirement.Symbol),
                CollateralClass = NormalizeOptional(requirement.CollateralClass),
                EvidencePath = NormalizeOptional(requirement.EvidencePath)
            }).ToArray();
        var warnings = (request.Warnings ?? Array.Empty<string>())
            .Where(static warning => !string.IsNullOrWhiteSpace(warning))
            .Select(static warning => warning.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();

        return new MarginSnapshotDto(
            snapshotId, request.AccountId, request.EffectiveAt, request.RecordedAt ?? now, currency,
            request.MarginType, request.MarginCallStatus, request.InitialMargin, request.MaintenanceMargin,
            request.ExcessLiquidity, request.BuyingPower, request.SpecialMemorandumAccount, request.LoanBalance,
            request.DebitBalance, request.CreditBalance, request.CollateralValue, request.MarginableSecuritiesValue,
            request.NonMarginableSecuritiesValue, request.MarginUtilization, Math.Max(0, request.MissingRequirementCount),
            Math.Max(0, request.MissingCollateralClassificationCount), Math.Max(0, request.ConcentrationLimitBreachCount),
            request.IsLiveAccount, request.ApprovedForLiveMargin, requirements, warnings,
            NormalizeOptional(request.ProviderId), NormalizeOptional(request.ExternalAccountId), request.FreshUntil,
            NormalizeOptional(request.AgreementEvidencePath), NormalizeOptional(request.SnapshotEvidencePath),
            NormalizeOptional(request.CorrelationId));
    }

    internal static void EnsureAllowed(
        AccountSummaryDto summary, string operation, bool isBackfill = false, bool allowSuspended = false)
    {
        if ((summary.OperationalStatus == AccountOperationalStatusDto.Closed && !isBackfill) ||
            (summary.OperationalStatus == AccountOperationalStatusDto.Suspended && !allowSuspended))
            throw new AccountStatusPolicyException(summary.OperationalStatus, operation, isBackfill);
    }
}
